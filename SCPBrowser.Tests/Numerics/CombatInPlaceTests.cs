using System.Diagnostics;
using System.Security.Cryptography;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using Xunit.Abstractions;

namespace SCPBrowser.Tests.Numerics;

/// <summary>
/// ComBat on the measured values written into the matrix itself gives the same bits as the corrected copy
/// <see cref="ComBatService.ApplyOnObserved"/> returns, leaves the unmeasured entries as they were, and writes nothing
/// when the correction fails, so the engine can retry without the covariate from the same values.
/// </summary>
public class CombatInPlaceTests(ITestOutputHelper output)
{
    private sealed record Batched(double[,] Data, bool[,] Observed, List<int> Batches, List<int> Covariate);

    // Samples by features with about measuredShare of the entries measured; sample s is in batch s mod batches and at
    // covariate level (s / batches) mod levels, so every batch holds every level. Each feature has its own level, a batch
    // offset and a covariate effect plus noise; unmeasured entries hold 0, as the engine leaves them.
    private static Batched Matrix(int samples, int features, int batches, int levels, double measuredShare, int seed)
    {
        var rng = new Random(seed);
        var batchOf = Enumerable.Range(0, samples).Select(s => s % batches).ToList();
        var covariate = Enumerable.Range(0, samples).Select(s => (s / batches) % levels).ToList();
        var offset = Enumerable.Range(0, batches).Select(_ => 2 * rng.NextDouble() - 1).ToArray();
        var data = new double[samples, features];
        var observed = new bool[samples, features];
        for (int f = 0; f < features; f++)
        {
            double level = 10 + 5 * rng.NextDouble(), effect = rng.NextDouble(), scale = 1 + f % 3 * 0.2;
            for (int s = 0; s < samples; s++)
            {
                observed[s, f] = rng.NextDouble() < measuredShare;
                if (observed[s, f])
                    data[s, f] = level + scale * offset[batchOf[s]] + effect * covariate[s] + 0.5 * (rng.NextDouble() - 0.5);
            }
        }
        return new Batched(data, observed, batchOf, covariate);
    }

    private static void AssertSameBits(double[,] expected, double[,] actual)
    {
        Assert.Equal(expected.GetLength(0), actual.GetLength(0));
        Assert.Equal(expected.GetLength(1), actual.GetLength(1));
        for (int i = 0; i < expected.GetLength(0); i++)
            for (int j = 0; j < expected.GetLength(1); j++)
                Assert.True(BitConverter.DoubleToInt64Bits(expected[i, j]) == BitConverter.DoubleToInt64Bits(actual[i, j]),
                    $"[{i},{j}]: {expected[i, j]:R} against {actual[i, j]:R}");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void InPlaceGivesTheBitsOfTheCopyAndLeavesUnmeasuredEntriesAlone(bool withCovariate)
    {
        var m = Matrix(60, 40, 3, 2, 0.6, 2027);
        // Feature 0 measured in batch 0 only: neither way corrects it.
        for (int s = 0; s < 60; s++) m.Observed[s, 0] = s % 3 == 0;
        var input = (double[,])m.Data.Clone();
        var covariate = withCovariate ? m.Covariate : null;

        var combat = new ComBatService();
        var copy = combat.ApplyOnObserved(m.Data, m.Observed, m.Batches, covariate);
        AssertSameBits(input, m.Data);

        var inPlace = combat.CorrectObservedInPlace(m.Data, m.Observed, m.Batches, covariate);
        Assert.True(copy.Success && inPlace.Success);
        Assert.Same(m.Data, inPlace.CorrectedData);
        AssertSameBits(copy.CorrectedData, m.Data);
        Assert.Equal(1, inPlace.FeaturesNotCorrected);
        Assert.Equal(copy.FeaturesNotCorrected, inPlace.FeaturesNotCorrected);

        int changed = 0;
        for (int s = 0; s < 60; s++)
            for (int f = 0; f < 40; f++)
            {
                if (!m.Observed[s, f] || f == 0)
                    Assert.Equal(input[s, f], m.Data[s, f]);
                else if (input[s, f] != m.Data[s, f])
                    changed++;
            }
        Assert.True(changed > 1000, $"{changed} measured entries corrected");
    }

    [Theory]
    [InlineData(true, "DDE8F5800CF3B6B2")]
    [InlineData(false, "01C2DA28C9C64F50")]
    public void TheCorrectedValuesAreTheBitsOfTheCorrectionBeforeItWorkedInPlace(bool withCovariate, string hashBefore)
    {
        // The hashes of ApplyOnObserved's result on this matrix from the code that cloned the matrix and kept every
        // feature's standardised values at full length, run before the change.
        var m = Matrix(60, 40, 3, 2, 0.6, 2027);
        for (int s = 0; s < 60; s++) m.Observed[s, 0] = s % 3 == 0;
        var result = new ComBatService().CorrectObservedInPlace(m.Data, m.Observed, m.Batches, withCovariate ? m.Covariate : null);
        Assert.True(result.Success);
        Assert.Equal(hashBefore, Hash(m.Data));
    }

    [Fact]
    public void AFailedCorrectionWritesNothing()
    {
        // The covariate is the batch: the design is rank-deficient and the correction fails before writing anything.
        var m = Matrix(30, 20, 3, 2, 0.7, 2028);
        var input = (double[,])m.Data.Clone();
        var result = new ComBatService().CorrectObservedInPlace(m.Data, m.Observed, m.Batches, m.Batches);
        Assert.False(result.Success);
        AssertSameBits(input, m.Data);

        // A measured value that is not a number fails the same way.
        m.Data[4, 7] = double.NaN;
        m.Observed[4, 7] = true;
        input = (double[,])m.Data.Clone();
        Assert.False(new ComBatService().CorrectObservedInPlace(m.Data, m.Observed, m.Batches, m.Covariate).Success);
        AssertSameBits(input, m.Data);
    }

    private static string Hash(double[,] m)
    {
        var bytes = new byte[m.Length * sizeof(double)];
        Buffer.BlockCopy(m, 0, bytes, 0, bytes.Length);
        return Convert.ToHexString(SHA256.HashData(bytes))[..16];
    }

    // The highest managed heap seen while run runs, above the heap after a full collection just before it, sampled every
    // millisecond on another thread.
    private static (long PeakBytes, long Milliseconds) PeakHeap(Action run)
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        long baseline = GC.GetTotalMemory(true);
        long peak = baseline;
        using var stop = new CancellationTokenSource();
        var sampler = Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                long now = GC.GetTotalMemory(false);
                if (now > Interlocked.Read(ref peak)) Interlocked.Exchange(ref peak, now);
                Thread.Sleep(1);
            }
        });
        var watch = Stopwatch.StartNew();
        run();
        watch.Stop();
        long last = GC.GetTotalMemory(false);
        if (last > peak) peak = last;
        stop.Cancel();
        sampler.Wait();
        return (Interlocked.Read(ref peak) - baseline, watch.ElapsedMilliseconds);
    }

    /// <summary>
    /// 3,000 samples by 5,000 features, half of the entries measured, 10 batches and a covariate of 5 levels: the hash of
    /// the corrected values, the time and the peak managed heap above the input, for the copy and in place. Opt-in.
    /// </summary>
    [BenchmarkFact]
    [Trait(TestCategory.Name, TestCategory.Slow)]
    public void LargeMatrixHashTimeAndPeakHeap()
    {
        var m = Matrix(3000, 5000, 10, 5, 0.5, 2029);
        double inputMb = m.Data.Length * (sizeof(double) + sizeof(bool)) / 1048576.0;
        output.WriteLine($"input {m.Data.GetLength(0)} x {m.Data.GetLength(1)}, {inputMb:F0} MB with its mask");

        ComBatService.ComBatResult copy = null!;
        var (copyPeak, copyMs) = PeakHeap(() => copy = new ComBatService().ApplyOnObserved(m.Data, m.Observed, m.Batches, m.Covariate));
        Assert.True(copy.Success, copy.ErrorMessage);
        output.WriteLine($"copy: {copyMs} ms, peak heap above the input {copyPeak / 1048576.0:F0} MB, hash {Hash(copy.CorrectedData)}");
        string copyHash = Hash(copy.CorrectedData);
        copy = null!;

        ComBatService.ComBatResult inPlace = null!;
        var (inPlacePeak, inPlaceMs) = PeakHeap(() => inPlace = new ComBatService().CorrectObservedInPlace(m.Data, m.Observed, m.Batches, m.Covariate));
        Assert.True(inPlace.Success, inPlace.ErrorMessage);
        output.WriteLine($"in place: {inPlaceMs} ms, peak heap above the input {inPlacePeak / 1048576.0:F0} MB, hash {Hash(m.Data)}");
        Assert.Equal(copyHash, Hash(m.Data));
    }
}
