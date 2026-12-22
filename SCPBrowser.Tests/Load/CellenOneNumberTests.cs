using System.Globalization;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Load;

/// <summary>
/// The numbers of a cellenONE sheet have a decimal point. A sheet that writes a comma is refused with its file and line: the
/// comma was dropped, so 25,53 became 2553 and every position and diameter of the run went wrong together. No reader of this
/// program accepts a thousands separator by a number style that drops it.
/// </summary>
public sealed class CellenOneNumberTests : IDisposable
{
    private readonly ScratchFolder _scratch = TestData.Scratch("cellenonenumbers");

    public void Dispose() => _scratch.Dispose();

    /// <summary>A run of one cell at X 100, Y 75.5, diameter 25.53, elongation 1.2, circularity 0.91, intensity 88.</summary>
    private string RunFolder(Func<double, string> number, string sheet = "R_isolated.xls")
    {
        string dir = Path.Combine(_scratch.Path, Guid.NewGuid().ToString("N") + ".Run");
        CellenOneRunFolder.Write(dir, [CellenOneRunFolder.OneCell], CellenOneRunFolder.Image());
        string meta = File.ReadAllLines(Path.Combine(dir, "R_isolated.xls"))[1];
        string data = string.Join('\t', new[] { 1, 100, 75.5, 25.53, 1.2, 0.91, 88 }.Select(number));
        File.WriteAllLines(Path.Combine(dir, sheet), ["header", meta, data]);
        return dir;
    }

    [Fact]
    public void ASheetWithDecimalPointsIsReadAsWritten()
    {
        var cell = Assert.Single(CellenOneParser.ParseRun(RunFolder(v => v.ToString(CultureInfo.InvariantCulture))).Cells);

        Assert.Equal((100.0, 75.5, 25.53, 1.2, 0.91, 88.0), (cell.ImageX, cell.ImageY, cell.Diameter, cell.Elongation, cell.Circularity, cell.Intensity));
    }

    [Theory]
    [InlineData("R_isolated.xls")]
    [InlineData("R_geoprops.xls")]
    public void ASheetWithDecimalCommasIsRefusedWithItsFileAndLine(string sheet)
    {
        string dir = RunFolder(v => v.ToString(CultureInfo.GetCultureInfo("pt-BR")), sheet);

        var refused = Assert.Throws<InvalidDataException>(() => CellenOneParser.ParseRun(dir));

        Assert.StartsWith($"'{sheet}' writes numbers with a comma (line 3: \"75,5\" has a comma).", refused.Message);
        Assert.Contains("Nothing was imported", refused.Message);
    }

    [Fact]
    public void NoReaderOfTheProgramParsesWithTheStyleThatDropsACommaSeparator()
    {
        string root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "SCPBrowser.sln")))
            root = Path.GetDirectoryName(root) ?? throw new DirectoryNotFoundException("SCPBrowser.sln not found above the tests.");
        var uses = Directory.EnumerateFiles(Path.Combine(root, "SCPBrowser"), "*.cs", SearchOption.AllDirectories)
            .Where(file => !file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}"))
            .SelectMany(file => File.ReadLines(file).Select((line, i) => (file, line, i))
                .Where(at => at.line.Contains("NumberStyles.Any") && !at.line.TrimStart().StartsWith("//"))
                .Select(at => $"{Path.GetFileName(at.file)}:{at.i + 1}"));

        Assert.Empty(uses);
    }
}
