using System.IO.Compression;
using System.Reflection;
using System.Security;
using System.Windows.Controls;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.State;

namespace SCPBrowser.Tests.Load;

/// <summary>
/// Which part of an Excel workbook a new import reads: the first visible tab, whatever the number of its file; the protein
/// groups of a pg_matrix with the genes of its Genes column; every sample, an empty one too, and no column of text. An
/// import made before keeps what it read, and the open says how a new one would differ.
/// </summary>
[Collection(TimingLogCollection.Name)] // serial with the other tests that open the main window
public sealed class GeneMatrixSheetTests : IDisposable
{
    private readonly ScratchFolder _scratch = TestData.Scratch("genematrixsheet");

    public void Dispose() => _scratch.Dispose();

    private sealed record Tab(string Name, string File, IReadOnlyList<IReadOnlyList<object?>> Rows, string? State = null);

    /// <summary>A workbook whose tabs, in this order, are the files named.</summary>
    private string Workbook(params Tab[] tabs)
    {
        string path = Path.Combine(_scratch.Path, Guid.NewGuid().ToString("N") + ".xlsx");
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        void Part(string name, string xml)
        {
            using var writer = new StreamWriter(zip.CreateEntry(name).Open());
            writer.Write(xml);
        }
        foreach (var tab in tabs)
            Part("xl/worksheets/" + tab.File, GeneMatrixAnnotationTests.SheetXml(tab.Rows));
        Part("xl/workbook.xml", "<workbook xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\" " +
            "xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\"><sheets>" +
            string.Concat(tabs.Select((tab, i) => $"<sheet name=\"{SecurityElement.Escape(tab.Name)}\" sheetId=\"{i + 1}\"" +
                (tab.State == null ? "" : $" state=\"{tab.State}\"") + $" r:id=\"rId{i + 1}\"/>")) + "</sheets></workbook>");
        Part("xl/_rels/workbook.xml.rels", "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">" +
            string.Concat(tabs.Select((tab, i) => $"<Relationship Id=\"rId{i + 1}\" " +
                "Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" " +
                $"Target=\"worksheets/{tab.File}\"/>")) + "</Relationships>");
        return path;
    }

    private static IReadOnlyList<IReadOnlyList<object?>> Matrix(double value) => [["Genes", "run1", "run2"], ["ACTB", value, 2.0]];

    private static readonly GeneMatrixReading First = GeneMatrixReading.FromRecord("{\"source\":\"xlsx-gene-matrix\",\"repeatedGenes\":\"summed\"}");

    [Fact]
    public void TheFirstVisibleTabIsReadWhateverItsFileIsCalled()
    {
        // The user moved the matrix before the notes, and hid an old copy in front of both.
        string path = Workbook(new("old", "sheet3.xml", Matrix(30), "hidden"), new("Matrix", "sheet2.xml", Matrix(20)), new("Notes", "sheet1.xml", Matrix(10)));
        var notes = new GeneMatrixNotes();

        Assert.Equal(20, XlsxGeneMatrixParser.Parse(path, notes).ProteinQuantMatrix["ACTB"]["run1"]);
        Assert.Equal(("Matrix", "Matrix", 2), (notes.Sheet, notes.FirstTab, notes.Tabs));

        // As an import made before reads it, for the numbers the project shows.
        notes = new GeneMatrixNotes();
        Assert.Equal(10, XlsxGeneMatrixParser.Parse(path, notes, First).ProteinQuantMatrix["ACTB"]["run1"]);
        Assert.Contains("It read the sheet \"Notes\", which is not the first one the workbook shows (\"Matrix\").",
            GeneMatrixImport.KeptMessage("m.xlsx", notes, First));
        Assert.Null(GeneMatrixImport.KeptMessage("m.xlsx", notes, GeneMatrixReading.Current));
    }

    [Fact]
    public void AProteinGroupMatrixKeepsItsGroupsAndTheirGenes()
    {
        string path = Workbook(new Tab("pg", "sheet1.xml",
        [
            ["Protein.Group", "Protein.Names", "Genes", "First.Protein.Description", "run1", "run2"],
            ["P60709;P63261", "ACTB_HUMAN", "ACTB;ACTG1", "Actin", 100.0, 50.0],
            ["Q9XXXX", "X_HUMAN", null, "No gene", 5.0, null],
        ]));

        var data = XlsxGeneMatrixParser.Parse(path);

        Assert.True(data.RowsAreProteinGroups);
        Assert.Equal("protein groups", data.MatrixRowsName);
        Assert.Equal(["P60709;P63261", "Q9XXXX"], data.ProteinQuantMatrix.Keys);
        Assert.Equal(new Dictionary<string, string> { ["P60709;P63261"] = "ACTB;ACTG1" }, data.ProteinToGeneMap);
        Assert.Equal((2, 1), (data.ProteinCountPerFile["run1"], data.ProteinCountPerFile["run2"]));

        var earlier = XlsxGeneMatrixParser.Parse(path, null, First);
        Assert.False(earlier.RowsAreProteinGroups);
        Assert.Equal("P60709;P63261", earlier.ProteinToGeneMap["P60709;P63261"]);
        Assert.Equal(data.ProteinQuantMatrix, earlier.ProteinQuantMatrix);

        Assert.False(XlsxGeneMatrixParser.Parse(Workbook(new Tab("g", "sheet1.xml", Matrix(1)))).RowsAreProteinGroups);
    }

    private string WithAnEmptyWell() => Workbook(new Tab("Matrix", "sheet1.xml",
    [
        ["Genes", "Comment", "cell1", "blank1", "blank2", "text", ""],
        ["ACTB", "housekeeping", 100.0, null, "NA", "1,5", null],
        ["KRT1", "skin", 5.0, null, 0.0, null, null],
    ]));

    [Fact]
    public void AnEmptySampleStaysARunAndAColumnOfTextIsNone()
    {
        var notes = new GeneMatrixNotes();

        var data = XlsxGeneMatrixParser.Parse(WithAnEmptyWell(), notes);

        Assert.Equal(["blank1", "blank2", "cell1", "text"], data.RawFileNames);
        Assert.Equal((0, 0, 0.0), (data.ProteinCountPerFile["blank1"], data.PeptideCountPerFile["blank1"], data.TotalIonCurrentPerFile["blank1"]));
        Assert.Empty(data.ProteinsPerFile["blank1"]);
        Assert.Equal(["blank1", "blank2"], notes.EmptySamples);
        Assert.Equal(["Comment"], notes.TextColumns);
        Assert.Empty(notes.Unread);
        Assert.Equal(["cell1"], XlsxGeneMatrixParser.Parse(WithAnEmptyWell(), null, First).RawFileNames);
    }

    /// <summary>What the dialog says under the file, and the import of a matrix with an empty well: the well is a run of the project.</summary>
    [Fact]
    public async Task TheDialogNamesTheSheetAndWhatItLeavesOutAndTheEmptyWellIsImported()
    {
        string project = Path.Combine(_scratch.Path, "project.db");
        await new ProjectDatabaseService(project).CreateProjectAsync("sheet", "");
        var service = new ParquetDataService(project);
        using var messages = TestMessages.Start();

        var (summary, header, written) = await Sta.RunAsync(async () =>
        {
            const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
            var dialog = new ImportGeneMatrixDialog(service, new PlateService(project), _scratch.Path);
            try
            {
                typeof(ImportGeneMatrixDialog).GetMethod("PickFile", Private)!.Invoke(dialog, [WithAnEmptyWell()]);
                string text = ((TextBlock)dialog.FindName("SummaryText")).Text;
                if (Environment.GetEnvironmentVariable("SCPBROWSER_RENDERS") != null)
                    await Renders.SaveAsync((System.Windows.FrameworkElement)dialog.Content, "gene-matrix-summary", dialog.Width, dialog.Height);
                bool imported = await (Task<bool>)typeof(ImportGeneMatrixDialog).GetMethod("ImportAsync", Private)!.Invoke(dialog, [null])!;
                return (text, (string)((DataGridTextColumn)dialog.FindName("DetectedColumn")).Header, imported);
            }
            finally
            {
                dialog.Close();
            }
        });
        var runs = (await service.GetRawFilesAsync()).ToDictionary(run => run.RawFileName, run => run.ProteinCount);
        SqlitePools.Release(project);

        Assert.Empty(messages.Where(m => m.IsProblem));
        Assert.Equal("Sheet \"Matrix\" · 4 samples · 2 genes · 0 condition(s) auto-detected from file paths · 3 detected values · " +
                     "2 with nothing detected (blank1, blank2) · 1 column(s) of text not read as samples (Comment).", summary);
        Assert.Equal("Detected genes", header);
        Assert.True(written);
        Assert.Equal(new Dictionary<string, int> { ["cell1"] = 2, ["blank1"] = 0, ["blank2"] = 0, ["text"] = 1 }, runs);
    }
}
