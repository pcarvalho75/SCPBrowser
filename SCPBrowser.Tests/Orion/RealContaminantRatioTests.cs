using System.Globalization;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using Xunit.Abstractions;

namespace SCPBrowser.Tests.Orion;

/// <summary>
/// The contaminant ratio on the real files, with the bundled contaminant list: a share of the signal for both engines.
/// A DIA-NN report's ratios are to the last bit what the matrix over the run total gives; an Orion result's are the
/// summed precursor quantities of its contaminants over those of its protein groups. Prints both for the record.
/// </summary>
public sealed class RealContaminantRatioTests(ITestOutputHelper output)
{
    [OrionDataTheory]
    [InlineData(OrionData.HelaDiaNn)]
    [InlineData(OrionData.K562DiaNn)]
    [InlineData(OrionData.Hela)]
    [InlineData(OrionData.K562)]
    [InlineData(OrionData.ThirtyCells)]
    [Trait(TestCategory.Name, TestCategory.Slow)]
    public async Task TheRatioIsAShareOfTheSignal(string file)
    {
        string path = OrionData.PathOf(file);
        bool orion = file.EndsWith(".orn", StringComparison.Ordinal);
        var data = orion ? OrionResultReader.Read(path)
            : await new ParquetDataService().LoadParquetFileAsync(path, ColumnMapping.CreateDiannDefault());
        var contaminants = data.ProteinQuantMatrix.Keys
            .Where(p => BundledContaminants.Matches(p, [data.ProteinToGeneMap.GetValueOrDefault(p)])).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var ratios = OrionContaminantTests.RatiosOf(data, contaminants);
        var matrixOverTotal = data.RawFileNames.ToDictionary(run => run, run =>
        {
            double sum = 0;
            foreach (var (protein, perRun) in data.ProteinQuantMatrix)
                if (contaminants.Contains(protein) && perRun.TryGetValue(run, out double value))
                    sum += value;
            return sum / data.TotalIonCurrentPerFile[run];
        });
        var all = OrionContaminantTests.RatiosOf(data, data.ProteinQuantMatrix.Keys);

        string Range(IEnumerable<double> values)
        {
            var sorted = values.Order().ToList();
            return string.Create(CultureInfo.InvariantCulture, $"min {sorted[0]:0.00000} median {sorted[sorted.Count / 2]:0.00000} max {sorted[^1]:0.00000}");
        }
        output.WriteLine($"{file}: {data.RawFileNames.Count} runs, {contaminants.Count} contaminant groups");
        output.WriteLine($"  matrix values over the run total: {Range(matrixOverTotal.Values)}; above 30%: {matrixOverTotal.Values.Count(v => v > 0.3)}");
        output.WriteLine($"  share of the signal:              {Range(ratios.Values)}; above 30%: {ratios.Values.Count(v => v > 0.3)}");
        output.WriteLine($"  every protein marked:             {Range(all.Values)}");
        output.WriteLine($"  protein groups' part of the total: {Range(data.RawFileNames.Select(run =>
            data.ProteinSignalPerFile.TryGetValue(run, out var signals) ? signals.Values.Sum() / data.TotalIonCurrentPerFile[run] : 1))}");

        Assert.All(all.Values, ratio => Assert.Equal(1.0, ratio, 9));
        if (!orion)
            foreach (string run in data.RawFileNames)
                Assert.Equal(matrixOverTotal[run], ratios[run]);
        else
            Assert.All(data.RawFileNames, run => Assert.True(ratios[run] > 2 * matrixOverTotal[run], run));
    }
}
