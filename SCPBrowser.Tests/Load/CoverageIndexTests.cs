using System.Reflection;
using System.Text;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.State;
using SCPBrowser.Tests.Views;

namespace SCPBrowser.Tests.Load;

/// <summary>
/// The protein coverage reads the reports and the FASTA in full for the first protein only: later proteins come from a
/// protein-to-peptide index and a FASTA offset index, with the result a full read gives, and an index is read again
/// when its file or the q-value thresholds change. The timing log says, per protein, which way it was read.
/// </summary>
[Collection(TimingLogCollection.Name)] // the timing log is process-wide
public sealed class CoverageIndexTests : IDisposable
{
    private readonly string _folder = TestData.NewScratchFolder("coverageindex");

    public void Dispose()
    {
        PerfLog.Stop();
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// <summary>
    /// Three proteins over four runs, rows of one protein interleaved with the others', several precursors of a
    /// peptide in one run, a row failing each q-value, and intensities whose sum depends on the order of addition.
    /// </summary>
    private static readonly List<ReportRow> Rows =
    [
        new("r1", "IDX1", "PEPAK", 0.1), new("r2", "IDX2", "PEPXK", 1e16), new("r1", "IDX1", "PEPAK", 0.2),
        new("r2", "IDX1", "PEPBK", 0.7), new("r3", "IDX1", "PEPAK", 1e16), new("r1", "IDX3", "PEPZK", 3.3),
        new("r2", "IDX1", "PEPAK", 0.3), new("r4", "IDX1", "PEPBK", 2.5, QValue: 0.5f), new("r3", "IDX2", "PEPYK", 0.1),
        new("r3", "IDX1", "PEPAK", -1e16), new("r4", "IDX1", "PEPAK", 0.4), new("r4", "IDX2", "PEPXK", 1),
        new("r2", "IDX1", "PEPCK", 9, ProteinQValue: 0.5f), new("r4", "IDX3", "PEPZK", 0.6), new("r1", "IDX1", "PEPBK", 0.15),
    ];

    /// <summary>Accessions and the FASTA's sequences: the sequence each one's protein group maps its peptides on.</summary>
    private static readonly (string Group, string Accession, string Sequence)[] Proteins =
    [
        ("IDX1", "ACC1", "MSPEPAKLLPEPBKGGPEPCKW"),
        ("IDX2", "ACC2", "AAPEPXKAAPEPYK"),
        ("IDX3", "ACC3", "MMPEPZKPEPZK"),
    ];

    /// <summary>
    /// A FASTA with a byte order mark, CR LF, LF and lone CR line ends, a generic header, a lower-case accession, an
    /// accession repeated by a later header, an entry with no sequence, and a last line without its line end.
    /// </summary>
    private static readonly string FastaText =
        ">sp|ACC1|P1_TEST first\r\nMSPEPAKLL\r\nPEPBKGG\r\nPEPCKW\r\n" +
        ">ACC2 generic header\nAAPEPXKAA\n PEPYK \n" +
        ">tr|acc3|P3_TEST\rMMPEPZK\rPEPZK\r" +
        ">sp|ACC1|P1_LATER repeated\nWWWWW\n" +
        ">sp|EMPTY|NO_SEQUENCE\n" +
        ">sp|ACC4|LAST\nKKPEPAK";

    private string WriteFasta()
    {
        string path = Path.Combine(_folder, "proteins.fasta");
        File.WriteAllBytes(path, [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes(FastaText)]);
        return path;
    }

    private async Task<string> WriteReportAsync(string name, IReadOnlyList<ReportRow> rows)
    {
        string path = Path.Combine(_folder, name);
        await SyntheticReport.WriteAsync(path, rows);
        return path;
    }

    /// <summary>The byte offset of a header in the FASTA file, after the byte order mark.</summary>
    private static long OffsetOf(string header) => 3 + Encoding.UTF8.GetByteCount(FastaText[..FastaText.IndexOf(header, StringComparison.Ordinal)]);

    /// <summary>
    /// The details of the timing log's "coverage" lines of these tests' protein groups, in order. The log is
    /// process-wide, and coverage drawn by other tests meanwhile writes lines of its own proteins.
    /// </summary>
    private static List<string> CoverageLines(string log) => File.ReadAllLines(log)
        .Select(line => line.Split('\t'))
        .Where(fields => fields.Length >= 4 && fields[1] == "coverage" && fields[3].StartsWith("IDX", StringComparison.Ordinal))
        .Select(fields => fields[3]).ToList();

    /// <summary>
    /// The peptides of a protein group as a full read in row order gives them: rows passing both q-values, of the runs
    /// asked for, intensities added in the order of the rows, runs counted once.
    /// </summary>
    private static Dictionary<string, (double Intensity, int CellCount)> ReadInFull(
        IEnumerable<ReportRow> rows, string group, HashSet<string>? runs)
    {
        var sums = new Dictionary<string, (double Intensity, HashSet<string> Runs)>();
        foreach (var row in rows)
        {
            if (row.QValue > ParquetDataService.DefaultQValueThreshold || row.ProteinQValue > ParquetDataService.DefaultQValueThreshold
                || row.ProteinGroup != group || (runs != null && !runs.Contains(row.Run)))
                continue;
            sums[row.Peptide] = sums.TryGetValue(row.Peptide, out var s)
                ? (s.Intensity + row.Quantity, s.Runs.Append(row.Run).ToHashSet())
                : (row.Quantity, new HashSet<string> { row.Run });
        }
        return sums.ToDictionary(kv => kv.Key, kv => (kv.Value.Intensity, kv.Value.Runs.Count));
    }

    /// <summary>Everything a coverage result holds, for an exact comparison.</summary>
    private static string Describe(ProteinCoverageResult? r) => r == null ? "null" : string.Join(" | ",
        r.Accession, r.ProteinSequence, r.SequenceLength, r.CoveragePercent.ToString("R"), r.UniquePeptideCount, r.TotalPeptideCount,
        string.Join(",", r.CoveragePerResidue), string.Join(",", r.IntensityPerResidue.Select(v => v.ToString("R"))),
        string.Join(";", r.MappedPeptides.Select(p => $"{p.Sequence}@{p.StartPosition}-{p.EndPosition}:{p.SummedIntensity:R}/{p.CellCount}")));

    [Fact]
    public async Task ASecondProteinIsReadFromTheIndexesWithoutAFullScan()
    {
        string fasta = WriteFasta();
        string report = await WriteReportAsync("report.parquet", Rows);
        string log = Path.Combine(_folder, "perf.log");
        var service = new ProteinCoverageService();

        PerfLog.Start(log);
        var first = await service.ComputeCoverageAsync(fasta, [report], "IDX1", "ACC1", selectedRuns: null);
        var second = await service.ComputeCoverageAsync(fasta, [report], "IDX2", "ACC2", selectedRuns: null);
        // Each later protein reads only the report's footer, to know the report is the one indexed, not its rows.
        var third = await service.ComputeCoverageAsync(fasta, [report], "IDX3", "ACC3", selectedRuns: null);
        PerfLog.Stop();

        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.NotNull(third);
        var lines = CoverageLines(log);
        Assert.Equal(3, lines.Count);
        Assert.Contains("full scan of 1 report(s), 13 rows indexed for 3 protein groups", lines[0]);
        Assert.Contains("FASTA indexed, sequence at byte 3", lines[0]);
        Assert.Contains("peptides from the index, no scan", lines[1]);
        Assert.DoesNotContain("full scan", lines[1]);
        Assert.Contains($"FASTA index, sequence at byte {OffsetOf(">ACC2")}", lines[1]);
        Assert.Contains("peptides from the index, no scan", lines[2]);
        Assert.Contains($"FASTA index, sequence at byte {OffsetOf(">tr|acc3")}", lines[2]);
    }

    public static TheoryData<string?> RunSelections => new() { null, "r1,r3", "r2,r4", "r4" };

    [Theory]
    [MemberData(nameof(RunSelections))]
    public async Task ProteinsReadFromTheIndexesEqualAFullRead(string? selection)
    {
        string fasta = WriteFasta();
        // Two reports, the second holding more rows of the same proteins: the rows add up across them in report order.
        var secondRows = Rows.Select(r => r with { Quantity = r.Quantity / 3 }).Reverse().ToList();
        string a = await WriteReportAsync("a.parquet", Rows), b = await WriteReportAsync("b.parquet", secondRows);
        HashSet<string>? runs = selection?.Split(',').ToHashSet();
        var shared = new ProteinCoverageService();

        foreach (var (group, accession, sequence) in Proteins)
        {
            var fromIndex = await shared.ComputeCoverageAsync(fasta, [a, b], group, accession, runs);
            var fromFreshRead = await new ProteinCoverageService().ComputeCoverageAsync(fasta, [a, b], group, accession, runs);

            var expectedPeptides = ReadInFull(Rows.Concat(secondRows), group, runs);
            var service = new ProteinCoverageService();
            var expectedMapped = service.MapPeptidesToProtein(sequence, expectedPeptides);

            Assert.Equal(Describe(fromFreshRead), Describe(fromIndex));
            Assert.NotNull(fromIndex);
            Assert.Equal(sequence, fromIndex!.ProteinSequence);
            Assert.Equal(expectedPeptides.Count, fromIndex.UniquePeptideCount);
            Assert.Equal(
                expectedMapped.Select(p => $"{p.Sequence}@{p.StartPosition}:{p.SummedIntensity:R}/{p.CellCount}"),
                fromIndex.MappedPeptides.Select(p => $"{p.Sequence}@{p.StartPosition}:{p.SummedIntensity:R}/{p.CellCount}"));
        }
    }

    [Fact]
    public async Task TheFastaIndexFindsTheSequencesReadingFromTheTopFinds()
    {
        string fasta = WriteFasta();
        var service = new ProteinCoverageService();

        Assert.Equal("MSPEPAKLLPEPBKGGPEPCKW", await service.GetProteinSequenceFromFastaAsync(fasta, "ACC1")); // the first of two headers
        Assert.Equal("MSPEPAKLLPEPBKGGPEPCKW", await service.GetProteinSequenceFromFastaAsync(fasta, "sp|ACC1|P1_TEST")); // first token
        Assert.Equal("AAPEPXKAAPEPYK", await service.GetProteinSequenceFromFastaAsync(fasta, "acc2"));
        Assert.Equal("MMPEPZKPEPZK", await service.GetProteinSequenceFromFastaAsync(fasta, "ACC3"));
        Assert.Equal("", await service.GetProteinSequenceFromFastaAsync(fasta, "EMPTY"));
        Assert.Equal("KKPEPAK", await service.GetProteinSequenceFromFastaAsync(fasta, "ACC4"));
        Assert.Null(await service.GetProteinSequenceFromFastaAsync(fasta, "MISSING"));
    }

    [Fact]
    public async Task AChangedReportFastaOrThresholdIsReadAgain()
    {
        string fasta = WriteFasta();
        string report = await WriteReportAsync("report.parquet", Rows);
        string log = Path.Combine(_folder, "perf.log");
        var service = new ProteinCoverageService();

        PerfLog.Start(log);
        await service.ComputeCoverageAsync(fasta, [report], "IDX1", "ACC1", null);
        // The report is replaced by one where P1 has a single row.
        await WriteReportAsync("report.parquet", [new("r1", "IDX1", "PEPBK", 5)]);
        File.SetLastWriteTimeUtc(report, File.GetLastWriteTimeUtc(report).AddMinutes(1));
        var afterReportChange = await service.ComputeCoverageAsync(fasta, [report], "IDX1", "ACC1", null);
        service.QValueThreshold = 0.001;
        await service.ComputeCoverageAsync(fasta, [report], "IDX1", "ACC1", null);
        File.AppendAllText(fasta, "\n>sp|ACC5|NEW\nPEPBK\n");
        var afterFastaChange = await service.ComputeCoverageAsync(fasta, [report], "IDX1", "ACC5", null);
        PerfLog.Stop();

        var lines = CoverageLines(log);
        Assert.Equal(4, lines.Count);
        Assert.Contains("full scan of 1 report(s), 1 rows indexed for 1 protein groups", lines[1]);
        Assert.Contains("FASTA index, sequence", lines[1]);
        Assert.Contains("full scan", lines[2]);
        Assert.Contains("peptides from the index, no scan", lines[3]);
        Assert.Contains("FASTA indexed", lines[3]);
        Assert.Equal(["PEPBK"], afterReportChange!.MappedPeptides.Select(p => p.Sequence));
        Assert.Equal(5.0, afterReportChange.MappedPeptides.Single().SummedIntensity);
        Assert.Equal("PEPBK", afterFastaChange!.ProteinSequence);
    }

    [Fact]
    public async Task AFastaReplacedAtTheSameSizeAndTimeIsReadAgain()
    {
        // Records of one length: the replacement moves A to where B was and puts C, a new accession, where A was.
        string fasta = Path.Combine(_folder, "same-size.fasta");
        File.WriteAllText(fasta, ">sp|ACCA|A\nAAAAKLLL\n>sp|ACCB|B\nCCCCKMMM\n");
        var service = new ProteinCoverageService();
        string? before = await service.GetProteinSequenceFromFastaAsync(fasta, "ACCA");
        long length = new FileInfo(fasta).Length;
        DateTime written = File.GetLastWriteTimeUtc(fasta);

        // Replaced in place at the same size, the write time put back, as a copy or a restore can leave it.
        File.WriteAllText(fasta, ">sp|ACCC|C\nEEEEKNNN\n>sp|ACCA|A\nAAAAKLLL\n");
        File.SetLastWriteTimeUtc(fasta, written);

        Assert.Equal("AAAAKLLL", before);
        Assert.Equal(length, new FileInfo(fasta).Length);
        Assert.Equal("AAAAKLLL", await service.GetProteinSequenceFromFastaAsync(fasta, "ACCA")); // its header moved
        Assert.Equal("EEEEKNNN", await service.GetProteinSequenceFromFastaAsync(fasta, "ACCC")); // not in the first file
        Assert.Null(await service.GetProteinSequenceFromFastaAsync(fasta, "ACCB"));               // no longer in the file
    }

    [Fact]
    public async Task AReportReplacedAtTheSameSizeAndTimeIsReadAgain()
    {
        string fasta = WriteFasta();
        string report = await WriteReportAsync("same-size.parquet", [new("r1", "IDX1", "PEPAK", 100), new("r2", "IDX1", "PEPBK", 300)]);
        var service = new ProteinCoverageService();
        var before = await service.ComputeCoverageAsync(fasta, [report], "IDX1", "ACC1", null);
        long length = new FileInfo(report).Length;
        DateTime written = File.GetLastWriteTimeUtc(report);

        // Another report of the same size: one intensity differs. The write time is put back.
        await WriteReportAsync("same-size.parquet", [new("r1", "IDX1", "PEPAK", 200), new("r2", "IDX1", "PEPBK", 300)]);
        File.SetLastWriteTimeUtc(report, written);
        var after = await service.ComputeCoverageAsync(fasta, [report], "IDX1", "ACC1", null);

        Assert.Equal(length, new FileInfo(report).Length);
        Assert.Equal(100.0, before!.MappedPeptides.Single(p => p.Sequence == "PEPAK").SummedIntensity);
        Assert.Equal(200.0, after!.MappedPeptides.Single(p => p.Sequence == "PEPAK").SummedIntensity);
    }

    [Fact]
    public async Task AThresholdChangedWhileTheIndexIsBuiltIsNotMixedIn()
    {
        string fasta = WriteFasta();
        string a = await WriteReportAsync("a.parquet", [new("r1", "IDX1", "PEPAK", 1)]);
        // PEPCK passes a q-value threshold of 0.1, not one of 0.01.
        string b = await WriteReportAsync("b.parquet", [new("r2", "IDX1", "PEPBK", 2), new("r2", "IDX1", "PEPCK", 3, QValue: 0.05f)]);
        var service = new ProteinCoverageService();
        var hook = typeof(ProteinCoverageService).GetField("_afterReportRead", BindingFlags.Instance | BindingFlags.NonPublic)!;

        // The threshold is changed to 0.1 between the two reports of the build started at 0.01, then put back.
        hook.SetValue(service, (Func<Task>)(() => { service.QValueThreshold = 0.1; return Task.CompletedTask; }));
        var during = await service.ComputeCoverageAsync(fasta, [a, b], "IDX1", "ACC1", null);
        hook.SetValue(service, null);
        service.QValueThreshold = 0.01;
        var back = await service.ComputeCoverageAsync(fasta, [a, b], "IDX1", "ACC1", null);
        service.QValueThreshold = 0.1;
        var looser = await service.ComputeCoverageAsync(fasta, [a, b], "IDX1", "ACC1", null);

        Assert.Equal(["PEPAK", "PEPBK"], during!.MappedPeptides.Select(p => p.Sequence));
        Assert.Equal(["PEPAK", "PEPBK"], back!.MappedPeptides.Select(p => p.Sequence));
        Assert.Equal(["PEPAK", "PEPBK", "PEPCK"], looser!.MappedPeptides.Select(p => p.Sequence));
    }
}
