using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using SCPBrowser.Tests.Infrastructure;
using Xunit.Abstractions;

namespace SCPBrowser.Tests.Classification;

/// <summary>
/// The cell-type profiles built from a count table are frozen: every type, gene (in order), median, mean, detection
/// share and cell count of a seeded synthetic table must stay exactly as they are, whatever the aggregation does
/// internally. The table includes the awkward cases: a cell listed under two types, a cell listed twice, a metadata
/// cell missing from the matrix, a cell with no type, decimals and zeros.
/// </summary>
public class CountTableAggregationTests(ITestOutputHelper output)
{
    private const string FrozenFingerprint = "EFF704E0E7577A87BD32A0EB89B10EDA5F78BB539EAB96070ED8C37B9121CE3D";

    private static (string matrix, string metadata) WriteSyntheticTable(string folder, int genes, int cells, int types, int seed)
    {
        var rng = new Random(seed);
        string matrix = Path.Combine(folder, "matrix.tsv");
        string metadata = Path.Combine(folder, "metadata.tsv");

        var lines = new List<string> { "gene\t" + string.Join('\t', Enumerable.Range(0, cells).Select(c => $"cell{c:D4}")) };
        for (int g = 0; g < genes; g++)
        {
            var row = new StringBuilder($"G{g:D5}");
            for (int c = 0; c < cells; c++)
            {
                double roll = rng.NextDouble();
                row.Append('\t').Append(roll < 0.55 ? "0"
                    : roll < 0.85 ? rng.Next(1, 500).ToString(CultureInfo.InvariantCulture)
                    : (rng.NextDouble() * 50).ToString("0.###", CultureInfo.InvariantCulture));
            }
            lines.Add(row.ToString());
        }
        File.WriteAllLines(matrix, lines);

        var meta = new List<string> { "CellID\tAge\tSex\tBatch\tCellType" };
        for (int c = 0; c < cells; c++)
        {
            string type = c % 17 == 5 ? "NA" : $"T{(c * 7 + c / 3) % types:D2}";
            meta.Add($"cell{c:D4}\tNA\tNA\tb{c % 3}\t{type}");
        }
        meta.Add("cell0003\tNA\tNA\tb0\tT01");                    // a cell listed under a second type
        meta.Add("cell0004\tNA\tNA\tb0\t" + meta[5].Split('\t')[4]); // a cell listed twice under its own type
        meta.Add("cell9999\tNA\tNA\tb0\tT02");                    // listed, but not in the matrix
        File.WriteAllLines(metadata, meta);
        return (matrix, metadata);
    }

    private static string Fingerprint(ParsedTranscriptomicData parsed)
    {
        var sb = new StringBuilder();
        foreach (var p in parsed.CellTypeProfiles)
        {
            sb.Append(p.CellType).Append('|').Append(p.CellCount).Append('\n');
            foreach (var (gene, median) in p.MedianExpression)
                sb.Append(gene).Append('\t')
                  .Append(median.ToString("R", CultureInfo.InvariantCulture)).Append('\t')
                  .Append(p.MeanExpression[gene].ToString("R", CultureInfo.InvariantCulture)).Append('\t')
                  .Append(p.PercentExpressing[gene].ToString("R", CultureInfo.InvariantCulture)).Append('\n');
        }
        foreach (var m in parsed.CellTypeMetadata)
            sb.Append(m.CellType).Append('|').Append(m.CellCount).Append('|').Append(m.GenesExpressed).Append('|')
              .Append(m.AgeRange).Append('|').Append(m.BatchInfo).Append('\n');
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
    }

    [Fact]
    public async Task ProfilesOfASyntheticCountTableAreUnchanged()
    {
        var (matrix, metadata) = WriteSyntheticTable(TestData.NewScratchFolder("aggregation"), genes: 300, cells: 120, types: 6, seed: 20261205);

        var parsed = await new TranscriptomicTsvParser().ParseTranscriptomicDataAsync(matrix, metadata);

        string actual = Fingerprint(parsed);
        output.WriteLine($"{parsed.CellTypeProfiles.Count} profiles, fingerprint {actual}");
        Assert.Equal(6, parsed.CellTypeProfiles.Count);
        Assert.Equal(FrozenFingerprint, actual);
    }
}
