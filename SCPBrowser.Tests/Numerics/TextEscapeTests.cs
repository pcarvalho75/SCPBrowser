using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using SCPBrowser.Controls;
using SCPBrowser.Services;
using SCPBrowser.Tests.Classification;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Numerics;

/// <summary>
/// Every CSV file and every XML, SVG or HTML page the program writes encodes text one way. A CSV field holding a comma,
/// a quote, a carriage return or a line feed stays one field of one record (the copies differed on line breaks: two
/// left them unquoted, one quoted LF only, one quoted every field); markup characters become entities (one copy also
/// turned apostrophes and accented letters into entities, which a UTF-8 page shows the same). Checked on the encoder and
/// through each writer that had its own copy.
/// </summary>
public class TextEscapeTests
{
    /// <summary>A comma, quotes, CRLF, LF and CR.</summary>
    private const string Nasty = "a,b \"q\" c\r\nd\ne\rf";
    /// <summary>Line breaks alone (CR, LF, CRLF), with no comma or quote to make a copy quote the field anyway.</summary>
    private const string Breaks = "one\rtwo\nthree\r\nfour";
    /// <summary>A carriage return alone, which one copy did not quote.</summary>
    private const string CarriageReturn = "one\rtwo";
    private const string Markup = "<b>R&D \"x\"</b>";

    /// <summary>The records of a CSV text as RFC 4180 reads them.</summary>
    private static List<List<string>> ParseCsv(string text)
    {
        var records = new List<List<string>>();
        var record = new List<string>();
        var field = new System.Text.StringBuilder();
        bool quoted = false, any = false;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (quoted)
            {
                if (c == '"' && i + 1 < text.Length && text[i + 1] == '"') { field.Append('"'); i++; }
                else if (c == '"') quoted = false;
                else field.Append(c);
                continue;
            }
            if (c == '"') { quoted = true; any = true; }
            else if (c == ',') { record.Add(field.ToString()); field.Clear(); any = true; }
            else if (c == '\r' || c == '\n')
            {
                if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                record.Add(field.ToString()); field.Clear();
                records.Add(record); record = new List<string>(); any = false;
            }
            else { field.Append(c); any = true; }
        }
        if (any || field.Length > 0) { record.Add(field.ToString()); records.Add(record); }
        return records;
    }

    [Fact]
    public void TheEncoderQuotesCommasQuotesAndEveryLineBreak()
    {
        Assert.Equal("plain", TextEscape.CsvField("plain"));
        Assert.Equal("", TextEscape.CsvField(null));
        Assert.Equal("", TextEscape.CsvField(""));
        Assert.Equal("\"a,b\"", TextEscape.CsvField("a,b"));
        Assert.Equal("\"say \"\"hi\"\"\"", TextEscape.CsvField("say \"hi\""));
        Assert.Equal("\"x\ry\"", TextEscape.CsvField("x\ry"));
        Assert.Equal("\"x\ny\"", TextEscape.CsvField("x\ny"));
        Assert.Equal("\"x\r\ny\"", TextEscape.CsvField("x\r\ny"));
        Assert.Equal(new[] { new List<string> { Nasty, "2" } }, ParseCsv(TextEscape.CsvField(Nasty) + ",2\r\n"));

        Assert.Equal("&lt;b&gt;R&amp;D &quot;x&quot;&lt;/b&gt;", TextEscape.Markup(Markup));
        Assert.Equal("it's\nnaïve", TextEscape.Markup("it's\nnaïve"));
        Assert.Equal("", TextEscape.Markup(null));
    }

    [Fact]
    public void ThePerCellCsvOfTheEvaluationKeepsEachRunOneField()
    {
        var report = new ClassifierEvaluationService.Report();
        report.PerCell.Add(new ClassifierEvaluationService.CellPrediction { RunName = Nasty, TrueLabel = "A", PredictedLabel = "B" });
        report.PerCell.Add(new ClassifierEvaluationService.CellPrediction { RunName = Breaks, TrueLabel = "B", PredictedLabel = "B" });
        string path = Path.Combine(TestData.NewScratchFolder("csv-evaluation"), "cells.csv");

        ClassifierEvaluationService.WritePerCellCsv(report, path);

        var records = ParseCsv(File.ReadAllText(path));
        Assert.Equal(3, records.Count);
        Assert.Equal(new[] { Nasty, "A", "B" }, records[1].Take(3));
        Assert.Equal(new[] { Breaks, "B", "B" }, records[2].Take(3));
        Assert.All(records, r => Assert.Equal(records[0].Count, r.Count));
    }

    [Fact]
    public void TheBenchmarkCsvAndPageEncodeTheRegimeName()
    {
        var rows = new List<ClassifierBenchmark.Row>
        {
            new() { Scorer = ClassifierBenchmark.Scorer.QScore, Regime = new ClassifierBenchmark.Regime(Breaks + Markup), Predictions = 4, Correct = 3 },
        };
        string folder = TestData.NewScratchFolder("csv-benchmark");

        ClassifierBenchmark.WriteCsv(rows, Path.Combine(folder, "benchmark.csv"));
        ClassifierBenchmark.WriteHtml(rows, [], Path.Combine(folder, "benchmark.html"), Markup);

        var records = ParseCsv(File.ReadAllText(Path.Combine(folder, "benchmark.csv")));
        Assert.Equal(2, records.Count);
        Assert.Equal(Breaks + Markup, records[1][1]);
        string html = File.ReadAllText(Path.Combine(folder, "benchmark.html"));
        Assert.Contains(TextEscape.Markup(Markup), html);
        Assert.DoesNotContain(Markup, html);
    }

    [Fact]
    public void TheBlankProteinCsvKeepsEachProteinOneField()
    {
        var data = new ProteomicsData();
        foreach (string run in new[] { "blank1", "blank2", "cell1" })
        {
            data.RawFileNames.Add(run);
            data.BiologicalConditionPerFile[run] = run.StartsWith("blank", StringComparison.Ordinal) ? "Blank" : "Cells";
            data.ProteinsPerFile[run] = new[] { Breaks };
        }
        data.ProteinQuantMatrix[Breaks] = data.RawFileNames.ToDictionary(r => r, _ => 100.0);
        var settings = new Models.NegativeControlSettings { Conditions = ["Blank"], RemovalEnabled = true, PerPlate = false };
        var plan = BackgroundRemovalService.BuildPlan(data, settings, null, null);

        string csv = BackgroundRemovalService.BlankProteinsCsv(BackgroundRemovalService.DescribeBlankProteins(data, plan));

        var records = ParseCsv(csv);
        Assert.Equal(2, records.Count);
        Assert.Equal(Breaks, records[1][0]);
        Assert.Equal(records[0].Count, records[1].Count);
    }

    [Fact]
    public void TheRunProteinsCsvKeepsTheRunOneField()
    {
        string path = Path.Combine(TestData.NewScratchFolder("csv-runproteins"), "run.csv");

        bool written = Sta.Run(() => new RunProteinsWindow(Breaks, [new RunProteinRow()], showRemoved: true, scopeNote: "")
            .WriteCsv(path));

        Assert.True(written);
        var records = ParseCsv(File.ReadAllText(path));
        Assert.Equal(2, records.Count);
        Assert.Equal(Breaks, records[1][0]);
        Assert.Equal(records[0].Count, records[1].Count);
    }

    [Fact]
    public void TheProteinMatrixCsvKeepsEachFieldOneField()
    {
        string path = Path.Combine(TestData.NewScratchFolder("csv-matrix"), "matrix.csv");
        var table = new System.Data.DataTable();
        table.Columns.Add(Nasty, typeof(string));
        table.Columns.Add("value", typeof(double));
        table.Columns.Add("note", typeof(string));
        table.Rows.Add(Breaks, 1.5, CarriageReturn);

        Sta.Run(() =>
        {
            var matrix = new ProteinMatrixControl();
            typeof(ProteinMatrixControl).GetField("_fullDataTable", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(matrix, table);
            matrix.WriteCsv(path);
        });

        var records = ParseCsv(File.ReadAllText(path));
        Assert.Equal(new[] { Nasty, "value", "note" }, records[0]);
        Assert.Equal(new[] { Breaks, "1.5", CarriageReturn }, records[1]);
    }

    [Fact]
    public void TheHeadlessPcaCsvKeepsTheRunOneField()
    {
        string path = Path.Combine(TestData.NewScratchFolder("csv-headless"), "pca.csv");
        var program = HeadlessEmbedProbe.ProgramType();
        var pca = new PCANipals.PcaResult { Scores = new double[,] { { 1.5 } }, VarianceExplained = new[] { 1.0 } };

        program.GetMethod("WritePcaCsv", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, [path, new List<string> { Breaks }, pca]);

        var records = ParseCsv(File.ReadAllText(path));
        Assert.Equal(3, records.Count);
        Assert.Equal(new[] { Breaks, "1.5" }, records[2]);
    }

    [Fact]
    public void TheEvaluationReportAndConfidenceMapEncodeClassNames()
    {
        var data = TestProjects.ClassData(classes: 2, cellsPerClass: 6, genes: 60, seed: 41);
        foreach (string run in data.RawFileNames)
            if (data.BiologicalConditionPerFile[run] == "C0")
                data.BiologicalConditionPerFile[run] = Markup;

        var report = ClassifierEvaluationService.Run(data, new ClassifierEvaluationService.Options
        {
            Folds = 2, Repeats = 1, RunLoocv = false, LearningCurveSizes = [], RunSubsetStability = false,
        });
        string evaluation = EvaluationReportBuilder.Build(report, Markup);
        string map = ConfidenceMapBuilder.BuildHtml(ConfidenceMapBuilder.Compute(data, ClassifierMethods.Profile), Markup);

        foreach (string page in new[] { evaluation, map })
        {
            Assert.Contains(TextEscape.Markup(Markup), page);
            Assert.DoesNotContain(Markup, page);
        }
    }

    [Fact]
    public void TheAnalysisReportPageEncodesItsText()
    {
        var wrap = typeof(ExportPLPControl).GetMethod("WrapReportInHtml", BindingFlags.Static | BindingFlags.NonPublic)!;

        string page = (string)wrap.Invoke(null, [Markup, Array.Empty<string>()])!;

        Assert.Contains(TextEscape.Markup(Markup), page);
        Assert.DoesNotContain(Markup, page);
    }

    [Fact]
    public void TheSvgExportEncodesItsTexts()
    {
        string svg = Sta.Run(() =>
        {
            var plotCanvas = new Canvas { Width = 100, Height = 100 };
            plotCanvas.Children.Add(new TextBlock { Text = Markup });
            var plotImage = new Border { Width = 100, Height = 100 };
            var figure = new StackPanel();
            figure.Children.Add(new TextBlock { Text = Markup });
            figure.Children.Add(plotImage);
            figure.Measure(new Size(400, 400));
            figure.Arrange(new Rect(0, 0, 400, 400));
            plotCanvas.Measure(new Size(100, 100));
            plotCanvas.Arrange(new Rect(0, 0, 100, 100));
            return PlotSvg.Write(figure, plotImage, plotCanvas);
        });

        Assert.Contains(TextEscape.Markup(Markup), svg);
        Assert.DoesNotContain(Markup, svg);
    }

    /// <summary>Finds HeadlessEmbed's program in its Release build, beside the tests' own build of the solution.</summary>
    private static class HeadlessEmbedProbe
    {
        public static Type ProgramType([System.Runtime.CompilerServices.CallerFilePath] string source = "")
        {
            string root = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(source)!, "..", ".."));
            string dll = Directory.GetFiles(Path.Combine(root, "HeadlessEmbed", "bin", "Release"), "HeadlessEmbed.dll", SearchOption.AllDirectories)
                .FirstOrDefault() ?? throw new FileNotFoundException("HeadlessEmbed is not built (Release).");
            return Assembly.LoadFrom(dll).GetType("HeadlessEmbed.Program") ?? throw new InvalidOperationException("HeadlessEmbed has no Program.");
        }
    }
}
