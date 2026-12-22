using Microsoft.Data.Sqlite;
using SCPBrowser.Services;
using SCPBrowser;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Classification;

/// <summary>
/// The names of a count table and of its cell metadata must meet: a table that gives no usable profile is refused before
/// the project's reference and labels are touched, a cell the table does not hold is left out of its type and reported,
/// and a gene or a cell that is written more than once counts once, with its larger value.
/// </summary>
public sealed class CountTableNamesTests : IDisposable
{
    private const string Header = "CellID\tAge\tSex\tBatch\tCellType";
    private readonly string _folder = TestData.NewScratchFolder("count-table-names");

    public void Dispose()
    {
        SqlitePools.ReleaseFolder(_folder);
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private string Write(string name, params string[] lines)
    {
        string path = Path.Combine(_folder, name);
        File.WriteAllLines(path, lines);
        return path;
    }

    /// <summary>Ten cells, cell-1 to cell-10, that all detect both genes.</summary>
    private string Matrix() => Write("matrix.tsv",
        "gene\t" + string.Join('\t', Enumerable.Range(1, 10).Select(i => $"cell-{i}")),
        "VIM\t" + string.Join('\t', Enumerable.Repeat("3", 10)),
        "ACTB\t" + string.Join('\t', Enumerable.Range(1, 10)));

    /// <summary>The ten cells, the first five of type T and the others of type B, named by <paramref name="name"/>.</summary>
    private string Metadata(Func<int, string> name, string header = Header) => Write("metadata.tsv",
        [header, .. Enumerable.Range(1, 10).Select(i => $"{name(i)}\tNA\tNA\tb1\t{(i <= 5 ? "T" : "B")}")]);

    private static Task<ParsedTranscriptomicData> ParseAsync(string matrix, string metadata) =>
        new TranscriptomicTsvParser().ParseTranscriptomicDataAsync(matrix, metadata);

    private static long Count(string path, string table)
    {
        using var connection = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT COUNT(*) FROM {table}";
        return (long)command.ExecuteScalar()!;
    }

    /// <summary>A project with a reference of types A and B and one stored label.</summary>
    private static async Task<string> LabelledProjectAsync()
    {
        string path = await TestProjects.CreateWithReferenceAsync(TestProjects.Reference([TestProjects.Gene(0), TestProjects.Gene(1)]));
        await TestProjects.AddRunsAsync(path, ["run0"], "Profile");
        await new CellTypeClassificationService(path).SaveCellTypeClassificationsAsync(
            new() { ["run0"] = new() { TopCellType = "A", Confidence = 0.8, ScorerMethod = "Profile" } }, "Profile");
        SqlitePools.Release(path);
        return path;
    }

    private static (long Profiles, long Types, long Labels) Stored(string path) =>
        (Count(path, "cell_type_profiles"), Count(path, "cell_type_metadata"), Count(path, "raw_file_cell_type_classifications"));

    [Fact]
    public async Task WhenNoNameMatchesNothingIsClearedAndBothSpellingsAreShown()
    {
        string project = await LabelledProjectAsync();
        var before = Stored(project);

        var refused = await Assert.ThrowsAsync<InvalidDataException>(() =>
            TranscriptomicConverterUtility.ConvertTsvToSqliteAsync(Matrix(), Metadata(i => $"cell.{i}"), project));
        SqlitePools.Release(project);

        Assert.Equal(before, Stored(project));
        Assert.True(before is { Profiles: > 0, Types: 2, Labels: 1 });
        Assert.Contains("None of the 10 cells", refused.Message);
        Assert.Contains("'cell.1', 'cell.2', 'cell.3'", refused.Message);
        Assert.Contains("'cell-1', 'cell-2', 'cell-3'", refused.Message);
        Assert.Contains("unchanged", refused.Message);
    }

    /// <summary>The write itself refuses types that hold no gene, whatever route they come from.</summary>
    [Fact]
    public async Task TypesWithoutAGeneAreRefusedByTheWriteBeforeAnythingIsCleared()
    {
        string project = await LabelledProjectAsync();
        var before = Stored(project);
        var empty = new ParsedTranscriptomicData
        {
            CellTypeProfiles = [new() { CellType = "T", CellCount = 5 }],
            CellTypeMetadata = [new() { CellType = "T", CellCount = 5 }],
        };

        await Assert.ThrowsAsync<InvalidDataException>(() => new ReferenceDataService().WriteTranscriptomicDataAsync(project, empty));
        SqlitePools.Release(project);

        Assert.Equal(before, Stored(project));
    }

    [Fact]
    public async Task ACellTheTableDoesNotHoldIsLeftOutOfItsTypeAndReported()
    {
        // Every second name differs: cell.2, cell.4, cell.6, cell.8, cell.10.
        var parsed = await ParseAsync(Matrix(), Metadata(i => i % 2 == 0 ? $"cell.{i}" : $"cell-{i}"));

        var t = parsed.CellTypeProfiles.Single(p => p.CellType == "T");
        var b = parsed.CellTypeProfiles.Single(p => p.CellType == "B");
        Assert.Equal((3, 2), (t.CellCount, b.CellCount));
        Assert.Equal(1.0, t.PercentExpressing["VIM"]);   // 3 of 5 before
        Assert.Equal(1.0, b.PercentExpressing["VIM"]);   // 2 of 5 before
        Assert.Equal([3, 2], parsed.CellTypeMetadata.Select(m => m.CellCount));
        string note = Assert.Single(parsed.Notes);
        Assert.Contains("5 of the 10 cells", note);
        Assert.Contains("'cell.2', 'cell.4', 'cell.6' and 2 more", note);
    }

    [Fact]
    public async Task ATypeWithNoCellInTheTableIsLeftOutAndNamed()
    {
        var parsed = await ParseAsync(Matrix(), Metadata(i => i > 5 ? $"other{i}" : $"cell-{i}"));

        Assert.Equal(["T"], parsed.CellTypeProfiles.Select(p => p.CellType));
        Assert.Equal(["T"], parsed.CellTypeMetadata.Select(m => m.CellType));
        Assert.Contains(parsed.Notes, n => n.Contains("1 cell type has no value") && n.Contains("'B'"));
    }

    [Theory]
    [InlineData("cell_id\tage\tsex\tbatch\tcell_type")]
    [InlineData("\"CellID\"\t\"Age\"\t\"Sex\"\t\"Batch\"\t\"CellType\"")]
    [InlineData("barcode\tage\tsex\tbatch\tcluster")]
    [InlineData("cell_id\tage\tsex\tbatch\tcell_type\tgenes\treads")]
    public async Task TheHeaderIsNoCellWhateverItsNames(string header)
    {
        var parsed = await ParseAsync(Matrix(), Metadata(i => $"cell-{i}", header));

        Assert.Equal(["T", "B"], parsed.CellTypeProfiles.Select(p => p.CellType));
        Assert.Equal(10, parsed.Metadata.Count);
        Assert.Empty(parsed.Notes);
    }

    [Fact]
    public async Task AMetadataFileWithoutAHeaderKeepsItsFirstCell()
    {
        string metadata = Write("noheader.tsv", "cell-1\tNA\tNA\tb1\tOnly", "cell-2\tNA\tNA\tb1\tT");

        var parsed = await ParseAsync(Matrix(), metadata);

        Assert.Equal(["Only", "T"], parsed.CellTypeProfiles.Select(p => p.CellType));
    }

    [Fact]
    public async Task ShortRowsAreCountedAndAFileOfThemIsRefusedWithTheColumnsItNeeds()
    {
        string some = Write("some.tsv", Header, "cell-1\tNA\tNA\tb1\tT", "cell-2\tT", "", "cell-3\tT");
        string all = Write("all.tsv", "CellID\tCellType", "cell-1\tT", "cell-2\tB");

        var parsed = await ParseAsync(Matrix(), some);
        var refused = await Assert.ThrowsAsync<InvalidDataException>(() => ParseAsync(Matrix(), all));

        Assert.Equal(1, parsed.CellTypeProfiles.Single().CellCount);
        Assert.Contains("2 rows", Assert.Single(parsed.Notes));
        Assert.Contains("row 3, 5", parsed.Notes[0]);
        Assert.Contains(TranscriptomicTsvParser.MetadataColumns, refused.Message);
    }

    [Theory]
    [InlineData("VIM", "VIM")]
    [InlineData("Vim", "VIM")]
    public async Task AGeneWithTwoRowsCountsOncePerCellWithItsLargerValue(string first, string second)
    {
        string matrix = Write("repeats.tsv",
            "gene\tcell-1\tcell-2\tcell-3\tcell-4",
            $"{first}\t2\t0\t9\t0",
            "ACTB\t1\t1\t1\t1",
            $"{second}\t5\t4\t1\t0");
        string metadata = Write("four.tsv", [Header, .. Enumerable.Range(1, 4).Select(i => $"cell-{i}\tNA\tNA\tb1\tT")]);

        var parsed = await ParseAsync(matrix, metadata);

        var profile = parsed.CellTypeProfiles.Single();
        Assert.Equal([first, "ACTB"], profile.MedianExpression.Keys);
        Assert.Equal(0.75, profile.PercentExpressing["VIM"]);      // 5 values over 4 cells, 1.25, before
        Assert.Equal(5.0, profile.MedianExpression["VIM"]);        // of 5, 4 and 9
        Assert.Equal(6.0, profile.MeanExpression["VIM"]);
        Assert.Contains($"1 gene has more than one row", Assert.Single(parsed.Notes));
        Assert.Contains($"'{first}'", parsed.Notes[0]);
    }

    /// <summary>A table saved with decimal commas holds no number: the refusal says so, with the first values.</summary>
    [Fact]
    public async Task ATableWithoutAReadableValueIsRefusedWithTheValuesItCouldNotRead()
    {
        string matrix = Write("commas.tsv", "gene\tcell-1\tcell-2", "VIM\t2,5\t3,1");
        string metadata = Write("two.tsv", Header, "cell-1\tNA\tNA\tb1\tT", "cell-2\tNA\tNA\tb1\tT");

        var refused = await Assert.ThrowsAsync<InvalidDataException>(() => ParseAsync(matrix, metadata));

        Assert.Contains("no value above zero", refused.Message);
        Assert.Contains("2 values", refused.Message);
        Assert.Contains("'2,5'", refused.Message);
    }

    [Fact]
    public async Task AFirstCellMissingFromTheMatrixIsNotMistakenForAHeader()
    {
        string metadata = Write("missingfirst.tsv", new[] { Header, "missing-cell\tNA\tNA\tb1\tOnlyMissing" }
            .Concat(Enumerable.Range(1, 10).Select(i => "cell-" + i + "\tNA\tNA\tb1\t" + (i <= 5 ? "T" : "B"))).ToArray());

        var parsed = await ParseAsync(Matrix(), metadata);

        Assert.Equal(11, parsed.Metadata.Count);
        Assert.Equal(["T", "B"], parsed.CellTypeMetadata.Select(m => m.CellType));
        Assert.Contains(parsed.Notes, note => note.Contains("1 of the 11 cells") && note.Contains("missing-cell"));
    }

    /// <summary>The same in a file without a header, where the missing cell is the first row and nobody shares its type.</summary>
    [Fact]
    public async Task AMissingFirstCellOfAFileWithoutAHeaderIsReportedToo()
    {
        string metadata = Write("noheader-missing.tsv", "missing-cell\tNA\tNA\tb1\tOnlyMissing", "cell-1\tNA\tNA\tb1\tT");

        var parsed = await ParseAsync(Matrix(), metadata);

        Assert.Contains(parsed.Notes, note => note.Contains("1 of the 2 cells") && note.Contains("missing-cell"));
    }

    /// <summary>Ages are compared as numbers when all of them are, whatever the computer's culture; others as text.</summary>
    [Theory]
    [InlineData("2", "10", "5", "2-10")]           // "10-5", as text
    [InlineData("0.5", "12", "1.5", "0.5-12")]
    [InlineData("P7", "P21", "NA", "P21-P7")]
    [InlineData("3", "NA", "3", "3")]
    public async Task TheAgeRangeOfATypeIsInTheOrderOfItsAges(string first, string second, string third, string range)
    {
        string metadata = Write("ages.tsv", Header, $"cell-1\t{first}\tNA\tb1\tT", $"cell-2\t{second}\tNA\tb1\tT", $"cell-3\t{third}\tNA\tb1\tT");

        var parsed = await ParseAsync(Matrix(), metadata);

        Assert.Equal(range, parsed.CellTypeMetadata.Single().AgeRange);
    }

    /// <summary>
    /// The header R writes, one name shorter than the rows, blank lines and a last line without an end are read as before;
    /// a gene whose first row gives a type nothing takes its place in that type where a later row gives it a value.
    /// </summary>
    [Fact]
    public async Task TheTableIsReadRowByRowWithTheSameNamesAndOrder()
    {
        string matrix = Path.Combine(_folder, "r.tsv");
        File.WriteAllText(matrix, "\"cell-1\"\t\"cell-2\"\r\n\r\nVIM\t0\t4\r\nACTB\t1\t2\r\nVIM\t3\t\r\nGAPDH\t0\t0");
        string metadata = Write("r-cells.tsv", Header, "cell-1\tNA\tNA\tb1\tT", "cell-2\tNA\tNA\tb1\tB");

        var parsed = await ParseAsync(matrix, metadata);

        var t = parsed.CellTypeProfiles.Single(p => p.CellType == "T");
        var b = parsed.CellTypeProfiles.Single(p => p.CellType == "B");
        Assert.Equal([("ACTB", 1.0), ("VIM", 3.0)], t.MedianExpression.Select(kv => (kv.Key, kv.Value)));
        Assert.Equal([("VIM", 4.0), ("ACTB", 2.0)], b.MedianExpression.Select(kv => (kv.Key, kv.Value)));
    }

    [Fact]
    public async Task ACellNameOverTwoColumnsCountsOnce()
    {
        string matrix = Write("columns.tsv", "gene\tcell-1\tcell-1\tcell-2", "VIM\t2\t8\t3");
        string metadata = Write("two.tsv", Header, "cell-1\tNA\tNA\tb1\tT", "cell-2\tNA\tNA\tb1\tT");

        var parsed = await ParseAsync(matrix, metadata);

        Assert.Equal(1.0, parsed.CellTypeProfiles.Single().PercentExpressing["VIM"]);
        Assert.Equal(5.5, parsed.CellTypeProfiles.Single().MedianExpression["VIM"]);
        Assert.Contains("1 cell name heads more than one column", Assert.Single(parsed.Notes));
    }

    /// <summary>
    /// The names and the values are one table. A rewrite that lands between the two reads is refused, and the profiles
    /// stay the numbers of the file the read began with: T is cells 1 and 3 (VIM 2 and 8, median 5) and B is cell 2 (VIM 9).
    /// </summary>
    [Fact]
    public async Task TheValuesStayWithTheCellsNamedWhenTheReadBegan()
    {
        string matrix = Write("stable.tsv",
            "gene\tcell-1\tcell-2\tcell-3",
            "VIM\t2\t9\t8",
            "ACTB\t0\t4\t0");
        string metadata = Write("stable-meta.tsv",
            Header,
            "cell-1\t2\tNA\tb1\tT",
            "cell-2\t10\tNA\tb1\tB",
            "cell-3\t5\tNA\tb1\tT");
        string swapped = string.Join('\n',
            "gene\tcell-2\tcell-1\tcell-3",
            "VIM\t100\t1\t1",
            "ACTB\t100\t1\t1");
        var rewrite = new RewriteBetweenPasses(matrix, swapped);

        var parsed = await new TranscriptomicTsvParser().ParseTranscriptomicDataAsync(matrix, metadata, rewrite);

        Assert.True(rewrite.Tried);
        Assert.True(rewrite.Refused);
        var t = parsed.CellTypeProfiles.Single(p => p.CellType == "T");
        var b = parsed.CellTypeProfiles.Single(p => p.CellType == "B");
        Assert.Equal(5.0, t.MedianExpression["VIM"]);
        Assert.Equal(5.0, t.MeanExpression["VIM"]);
        Assert.Equal(1.0, t.PercentExpressing["VIM"]);
        Assert.False(t.MedianExpression.ContainsKey("ACTB"));
        Assert.Equal(9.0, b.MedianExpression["VIM"]);
        Assert.Equal(9.0, b.MeanExpression["VIM"]);
        Assert.Equal(4.0, b.MedianExpression["ACTB"]);
        Assert.Equal(4.0, b.MeanExpression["ACTB"]);
        Assert.Equal(1.0, b.PercentExpressing["ACTB"]);
        Assert.Equal("2-5", parsed.CellTypeMetadata.Single(m => m.CellType == "T").AgeRange);
        Assert.Equal("10", parsed.CellTypeMetadata.Single(m => m.CellType == "B").AgeRange);
    }

    /// <summary>Rewrites the count table once the names are known and the values are not yet read.</summary>
    private sealed class RewriteBetweenPasses : IProgressReporter
    {
        private readonly string _path;
        private readonly string _replacement;
        public bool Tried { get; private set; }
        public bool Refused { get; private set; }

        public RewriteBetweenPasses(string path, string replacement)
        {
            _path = path;
            _replacement = replacement;
        }

        public void ReportMessage(string message) { }

        public void ReportProgress(string progress)
        {
            if (Tried || progress.Contains("cells and", StringComparison.Ordinal) == false)
                return;
            Tried = true;
            try
            {
                File.WriteAllText(_path, _replacement);
            }
            catch (IOException)
            {
                Refused = true;
            }
        }
    }
}
