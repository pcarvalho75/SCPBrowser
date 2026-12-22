using System.IO.Compression;
using System.Security;
using System.Text;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Load;

/// <summary>
/// A gene matrix with DIA-NN's annotation columns beside its samples imports only the samples: the numeric N.Sequences
/// and N.Proteotypic.Sequences columns are not read as two extra cells.
/// </summary>
public sealed class GeneMatrixAnnotationTests
{
    /// <summary>
    /// Writes the smallest workbook the reader accepts: one worksheet, text cells inline, numbers as numbers. A null
    /// value leaves the cell empty.
    /// </summary>
    internal static void WriteMatrix(string path, IReadOnlyList<IReadOnlyList<object?>> rows)
    {
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        using var writer = new StreamWriter(zip.CreateEntry("xl/worksheets/sheet1.xml").Open());
        writer.Write(SheetXml(rows));
    }

    /// <summary>The worksheet part of <see cref="WriteMatrix"/>.</summary>
    internal static string SheetXml(IReadOnlyList<IReadOnlyList<object?>> rows)
    {
        var sheet = new StringBuilder("<?xml version=\"1.0\" encoding=\"UTF-8\"?><worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><sheetData>");
        for (int r = 0; r < rows.Count; r++)
        {
            sheet.Append($"<row r=\"{r + 1}\">");
            for (int c = 0; c < rows[r].Count; c++)
            {
                string cell = $"{(char)('A' + c)}{r + 1}";
                switch (rows[r][c])
                {
                    case string text:
                        sheet.Append($"<c r=\"{cell}\" t=\"inlineStr\"><is><t>{SecurityElement.Escape(text)}</t></is></c>");
                        break;
                    case double number:
                        sheet.Append($"<c r=\"{cell}\"><v>{number.ToString(System.Globalization.CultureInfo.InvariantCulture)}</v></c>");
                        break;
                }
            }
            sheet.Append("</row>");
        }
        return sheet.Append("</sheetData></worksheet>").ToString();
    }

    [Fact]
    public void TwoNumericAnnotationColumnsDoNotImportAsCells()
    {
        string path = Path.Combine(TestData.NewScratchFolder("genematrix"), "matrix.xlsx");
        WriteMatrix(path,
        [
            ["Genes", "N.Sequences", "N.Proteotypic.Sequences", @"C:\data\A549\run1.raw", @"C:\data\HeLa\run2.raw"],
            ["GENE1", 3.0, 2.0, 1000.0, 2000.0],
            ["GENE2", 5.0, 4.0, 500.0, null],
        ]);

        ProteomicsData data = XlsxGeneMatrixParser.Parse(path);

        Assert.Equal(["run1.raw", "run2.raw"], data.RawFileNames);
        Assert.Equal(2, data.ProteinCountPerFile["run1.raw"]);
        Assert.Equal(1, data.ProteinCountPerFile["run2.raw"]);
        Assert.Equal(1500.0, data.TotalIonCurrentPerFile["run1.raw"]);
        Assert.Equal("A549", data.BiologicalConditionPerFile["run1.raw"]);
        Assert.All(data.ProteinQuantMatrix.Values, perRun => Assert.Equal(perRun.Keys.Order(), perRun.Keys.Where(data.RawFileNames.Contains).Order()));
    }
}
