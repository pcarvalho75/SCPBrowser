using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using Xunit.Abstractions;

namespace SCPBrowser.Tests.Filters;

/// <summary>
/// The protein filters on the two real DIA-NN 2.5.1 reports (opt-in, <see cref="OrionDataFactAttribute"/>), against
/// DIA2PLP's reference lists (the data folder's filters/dia2plp-reference): with every filter off each report parses to
/// the numbers of the release before the filters; read without SCPBrowser's per-row cuts, as DIA2PLP reads a report, the
/// rule removes exactly DIA2PLP's groups with its histogram; with the cuts, at q 0.01 it removes DIA2PLP's groups among
/// the groups SCPBrowser keeps, and at 2 peptides those and the groups whose peptides the cuts thin below 2. Each
/// comparison is written to the data folder's out-SBData/N4 folder.
/// </summary>
public sealed class RealDiannFilterTests
{
    private readonly ITestOutputHelper _output;

    public RealDiannFilterTests(ITestOutputHelper output) => _output = output;

    /// <summary>
    /// The parse of a report as numbers: protein groups, peptides, runs, and per run its protein groups, peptides and summed
    /// quantity, then the SHA-256 of every matrix cell (protein, run, value), sorted.
    /// </summary>
    private static string Digest(ProteomicsData data)
    {
        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture, $"groups {data.TotalProteinGroups}, peptides {data.TotalPeptides}, runs {data.RawFileNames.Count}");
        foreach (string run in data.RawFileNames)
            text.Append(CultureInfo.InvariantCulture,
                $"; {run}: {data.ProteinCountPerFile[run]} {data.PeptideCountPerFile[run]} {data.TotalIonCurrentPerFile[run]:R}");
        var cells = data.ProteinQuantMatrix
            .SelectMany(protein => protein.Value.Select(cell => string.Create(CultureInfo.InvariantCulture, $"{protein.Key}\t{cell.Key}\t{cell.Value:R}")))
            .Order(StringComparer.Ordinal);
        text.Append("; cells ").Append(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', cells)))));
        return text.ToString();
    }

    // Measured with ParquetDataService.cs as the release before the filters had it (6f11265), a project-less read.
    [OrionDataTheory]
    [InlineData(OrionData.HelaDiaNn, "groups 1144, peptides 4651, runs 1; 20250312_100ACN_150nl_Hela_250pg_5ul_6cmHY_glass_DIA_1_2_1_12743: "
        + "1144 4651 249657936.93849975; cells 82EA05D695A74571E0256D5465596981710A1AD3AB991B0879722CBAB34A7B1B")]
    [InlineData(OrionData.K562DiaNn, "groups 5940, peptides 60671, runs 1; 20261113 60SPD 500ng K562 5Da 100Hz: "
        + "5940 60671 175911274688.27222; cells FEAE4597B24844F8D9DE6E57E9868F5F8CEC1BCDAA5E124AF8E26B6178FAD710")]
    public async Task WithEveryFilterOffEachReportParsesAsTheReleaseBeforeTheFilters(string file, string before)
    {
        string path = OrionData.PathOf(file);
        var old = await new ParquetDataService().LoadParquetFileAsync(path, ColumnMapping.CreateDiannDefault());
        var preview = await new ParquetDataService().ReadImportPreviewAsync(path, SearchEngines.DiaNn,
            ProteinFilterValues.Off.WriteTo(new ImportOptions(), SearchEngines.DiaNn));

        _output.WriteLine(Digest(old));
        Assert.Equal(Digest(old), Digest(preview));
        Assert.Equal(before, Digest(old));
    }

    private static string ReferencePath(string file, string setting, string kind) =>
        TestData.RequireFile("filters", "dia2plp-reference", $"{Path.GetFileNameWithoutExtension(file)}__{setting}.{kind}");

    /// <summary>DIA2PLP's removed groups for <paramref name="file"/> at <paramref name="setting"/>.</summary>
    private static HashSet<string> ReferenceGroups(string file, string setting) =>
        File.ReadLines(ReferencePath(file, setting, "removed-groups.tsv")).Skip(1).Select(line => line.Split('\t')[0]).ToHashSet(StringComparer.Ordinal);

    /// <summary>DIA2PLP's summary lines for <paramref name="file"/> at <paramref name="setting"/>: total, kept, and its histogram as "bin kept/removed".</summary>
    private static (int Total, int Kept, string Bins) ReferenceSummary(string file, string setting)
    {
        var lines = File.ReadAllLines(ReferencePath(file, setting, "summary.txt"));
        int Value(string key) => int.Parse(lines.First(l => l.StartsWith(key + ": ", StringComparison.Ordinal))[(key.Length + 2)..], CultureInfo.InvariantCulture);
        var bins = lines.Where(l => l.StartsWith("bin ", StringComparison.Ordinal)).Select(l =>
        {
            var parts = l.Split(' ');
            return $"{parts[1]} {parts[2]["kept=".Length..]}/{parts[3]["removed=".Length..]}";
        });
        return (Value("total_protein_groups"), Value("kept"), string.Join(", ", bins));
    }

    private static string Bins(ProteinFilterSummary summary) => string.Join(", ", summary.PeptideBins.Select(bin =>
        $"{(bin.Peptides switch { null => "unavailable", ProteinGroupFilter.OverflowBin => "16+", int n => n.ToString(CultureInfo.InvariantCulture) })} {bin.Kept}/{bin.Removed}"));

    [OrionDataTheory]
    [InlineData(OrionData.HelaDiaNn)]
    [InlineData(OrionData.K562DiaNn)]
    public async Task TheGroupsRemovedAreDia2plpsAmongTheGroupsScpbrowserKeeps(string file)
    {
        string path = OrionData.PathOf(file);
        var options = new ImportOptions { ProteinGroupQ = 0.01, MinimumPeptides = 1 };
        var preview = await new ParquetDataService().ReadImportPreviewAsync(path, SearchEngines.DiaNn, options);
        var uncut = (await new ParquetDataService { QValueThreshold = 0, ProteinQValueThreshold = 0 }
            .ReadImportPreviewAsync(path, SearchEngines.DiaNn, options)).ProteinFilter!;
        var off = await new ParquetDataService().LoadParquetFileAsync(path, ColumnMapping.CreateDiannDefault());
        var ours = off.ProteinQuantMatrix.Keys.ToHashSet(StringComparer.Ordinal);
        var filter = preview.ProteinFilter!;
        var log = new StringBuilder();
        log.AppendLine(CultureInfo.InvariantCulture, $"{file}: q column {filter.QColumn}; {uncut.TotalGroups} groups without SCPBrowser's per-row cuts, {ours.Count} with them (Q.Value and PG.Q.Value at 0.01)");
        Assert.Equal(ours.Count, filter.TotalGroups);

        foreach (var (setting, values) in new[] { ("q-only", new ProteinFilterValues(0.01, 1, 0)), ("pep2-only", new ProteinFilterValues(-1, 2, 0)) })
        {
            var reference = ReferenceGroups(file, setting);
            var (total, kept, bins) = ReferenceSummary(file, setting);

            // Without the per-row cuts SCPBrowser reads the rows DIA2PLP reads: the same groups go, with the same histogram.
            var uncutSummary = uncut.Summarize(values, 0);
            var uncutRemoved = uncut.ExcludedGroups(values)!;
            log.AppendLine(CultureInfo.InvariantCulture,
                $"{setting} without the cuts: SCPBrowser {uncutSummary.KeptGroups} of {uncutSummary.TotalGroups} kept, DIA2PLP {kept} of {total}; removed sets equal: {uncutRemoved.SetEquals(reference)}");
            log.AppendLine("  SCPBrowser bins: " + Bins(uncutSummary));
            log.AppendLine("  DIA2PLP bins:    " + bins);
            Assert.Equal((total, kept), (uncutSummary.TotalGroups, uncutSummary.KeptGroups));
            Assert.True(uncutRemoved.SetEquals(reference));
            Assert.Equal(bins, Bins(uncutSummary));

            // With the cuts: DIA2PLP's groups among SCPBrowser's, and at 2 peptides also the groups the cuts thin below 2.
            var removed = filter.ExcludedGroups(values)!;
            var summary = filter.Summarize(values, 0);
            var expected = reference.Where(ours.Contains).ToHashSet(StringComparer.Ordinal);
            var onlyOurs = removed.Except(expected).Order(StringComparer.Ordinal).ToList();
            log.AppendLine(CultureInfo.InvariantCulture,
                $"{setting} with the cuts: SCPBrowser removes {removed.Count} of {summary.TotalGroups} (kept {summary.KeptGroups}); DIA2PLP's removed groups among SCPBrowser's: {expected.Count} (of its {reference.Count}; {reference.Count - expected.Count} are not among SCPBrowser's groups); only SCPBrowser removes {onlyOurs.Count}");
            log.AppendLine("  SCPBrowser bins: " + Bins(summary));
            foreach (string group in onlyOurs)
                log.AppendLine(CultureInfo.InvariantCulture, $"  only SCPBrowser removes {group}: kept by DIA2PLP and without the cuts; a peptide of it is on rows the per-row cuts drop");
            Assert.Empty(expected.Except(removed));
            if (setting == "q-only")
                Assert.Empty(onlyOurs);   // Global.PG.Q.Value is one value per group, whichever rows carry it
            Assert.All(onlyOurs, group => Assert.DoesNotContain(group, uncutRemoved));
            if (setting == "q-only")
                Assert.Equal(summary.KeptGroups, preview.TotalProteinGroups);
        }

        _output.WriteLine(log.ToString());
        string folder = TestData.PathOf("out-SBData", "N4");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, Path.GetFileNameWithoutExtension(file) + ".txt"), log.ToString());
    }
}
