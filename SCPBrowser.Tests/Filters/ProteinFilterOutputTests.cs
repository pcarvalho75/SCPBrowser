using System.Windows.Controls;
using SCPBrowser.Controls;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Filters;

public sealed class ProteinFilterOutputTests
{
    private static readonly ImportFilterRecord Selected = new("cells.orn", SearchEngines.Orion,
        new ProteinFilterValues(0.01, 2, 3), "group_q", HasPeptideLists: true, HasFragmentCounts: true);

    private static string SelectedMethods => Selected.FileName + " \u00b7 "
        + ProteinFilterText.Build(Selected.Values, Selected.QColumn, Selected.HasPeptideLists,
            Selected.HasFragmentCounts, Selected.Engine);

    [Fact]
    public async Task TheTextAndHtmlReportsDescribeTheSelectedImport()
    {
        using var scratch = TestData.Scratch("protein-filter-report");
        string project = Path.Combine(scratch.Path, "project.db");
        await new ProjectDatabaseService(project).CreateProjectAsync("Planted protein filters", "");
        string textPath = Path.Combine(scratch.Path, "analysis.txt");
        string htmlPath = Path.Combine(scratch.Path, "analysis.html");
        var data = PlantedData();
        try
        {
            await Sta.RunAsync(async () =>
            {
                var panel = new ExportPLPControl();
                var session = new ProjectSession(project);
                var content = new ExportPanelContent(data, new(), new(), new(), new(), new(), new(), new(), new(),
                    ["run1"], new(), null!, null);
                panel.FollowSession(session, () => Task.FromResult(content));
                Assert.True(await panel.ExportReportAsync(() => Task.FromResult(textPath)));
                Assert.True(await panel.ExportReportAsync(() => Task.FromResult(htmlPath)));
            });

            string[] report = File.ReadAllLines(textPath);
            int filters = Array.IndexOf(report, "Filters");
            Assert.True(filters >= 0);
            Assert.StartsWith("Protein filters", report[filters + 2]);
            Assert.Contains(SelectedMethods, report[filters + 2]);
            Assert.DoesNotContain(report, line => line.Contains("other.orn", StringComparison.Ordinal));

            string html = File.ReadAllText(htmlPath);
            string encoded = TextEscape.Markup(SelectedMethods);
            string subtitle = $"<p class=\"protein-filters\">{encoded}</p>";
            Assert.Contains(subtitle, html);
            Assert.DoesNotContain("other.orn", html);
            int body = html.IndexOf("<pre>", StringComparison.Ordinal);
            Assert.True(body > html.IndexOf(subtitle, StringComparison.Ordinal));
            Assert.DoesNotContain(encoded, html[body..]);
        }
        finally
        {
            SqlitePools.Release(project);
        }
    }

    [Fact]
    public Task TheProteinMatrixWrapsTheMethodsBelowItsExistingStatus() => Sta.RunAsync(async () =>
    {
        var matrix = new ProteinMatrixControl();
        matrix.UpdateMatrix(PlantedData());
        var status = Assert.IsType<TextBlock>(matrix.FindName("StatusText"));
        Assert.StartsWith("Displaying 1 proteins across 2 raw files", status.Text);
        Assert.Contains(Environment.NewLine + SelectedMethods, status.Text);
        Assert.Contains("other.orn \u00b7 Not filtered by protein q-value (filtering disabled).", status.Text);
        await Renders.SaveAsync(matrix, "protein-matrix-methods-planted", 1100, 420);
    });

    [Fact]
    public void TheExportedPlpNotesDescribeOnlyTheRunsInTheExport()
    {
        using var scratch = TestData.Scratch("protein-filter-plp");
        string path = Path.Combine(scratch.Path, "filtered.plp");
        var options = new PLPExportOptions
        {
            PrimaryLabelMode = PLPLabelMode.BioCondition,
            SecondaryLabelMode = PLPLabelMode.BioCondition,
        };
        var export = typeof(PLPExportService).GetMethod(nameof(PLPExportService.Export))!;
        export.Invoke(null, [new List<string> { "run1" }, PlantedData(), options, null, null, null, null, path, null]);
        object plp = Activator.CreateInstance(export.ReturnType, new FileInfo(path))!;
        string description = Assert.IsType<string>(export.ReturnType.GetProperty("Description")!.GetValue(plp));
        Assert.Contains(SelectedMethods, description);
        Assert.DoesNotContain("other.orn", description);
    }

    [Fact]
    public void PlpNotesCarryTheMethodsOnOnePatternLabSafeLine()
    {
        string methods = ProteinFilterText.Build(new ProteinFilterValues(0.01, 2, 0),
            "Global.PG.Q.Value", true, false, SearchEngines.DiaNn);
        string notes = PLPExportService.FileNotes("Selection", SearchEngines.DiaNn, new ProteomicsData(),
            "planted::import | " + Environment.NewLine + methods);

        Assert.Contains(methods, notes);
        Assert.DoesNotContain("::", notes);
        Assert.DoesNotContain('|', notes);
        Assert.DoesNotContain('\n', notes);
        Assert.DoesNotContain('\r', notes);
        Assert.Equal("Selection", PLPExportService.FileNotes("Selection", "", new ProteomicsData()));
    }

    [Fact]
    public async Task LegacyImportsWithoutFilterRecordsLeaveReportsAndMatrixUnchanged()
    {
        using var scratch = TestData.Scratch("legacy-filter-report");
        string project = Path.Combine(scratch.Path, "project.db");
        await new ProjectDatabaseService(project).CreateProjectAsync("Legacy project", "");
        string textPath = Path.Combine(scratch.Path, "analysis.txt");
        string htmlPath = Path.Combine(scratch.Path, "analysis.html");
        var legacy = new ProteomicsData
        {
            RawFileNames = ["run1"],
            BiologicalConditionPerFile = new() { ["run1"] = "A" },
            ProteinQuantMatrix = new() { ["P1"] = new() { ["run1"] = 10 } },
        };
        try
        {
            string statusText = "";
            await Sta.RunAsync(async () =>
            {
                var panel = new ExportPLPControl();
                var content = new ExportPanelContent(legacy, new(), new(), new(), new(), new(), new(), new(), new(),
                    ["run1"], new(), null!, null);
                panel.FollowSession(new ProjectSession(project), () => Task.FromResult(content));
                Assert.True(await panel.ExportReportAsync(() => Task.FromResult(textPath)));
                Assert.True(await panel.ExportReportAsync(() => Task.FromResult(htmlPath)));

                var matrix = new ProteinMatrixControl();
                matrix.UpdateMatrix(legacy);
                statusText = Assert.IsType<TextBlock>(matrix.FindName("StatusText")).Text;
            });

            Assert.DoesNotContain("Protein filters", File.ReadAllText(textPath), StringComparison.Ordinal);
            Assert.DoesNotContain("protein-filters", File.ReadAllText(htmlPath), StringComparison.Ordinal);
            Assert.DoesNotContain(Environment.NewLine, statusText, StringComparison.Ordinal);
        }
        finally
        {
            SqlitePools.Release(project);
        }
    }

    private static ProteomicsData PlantedData() => new()
    {
        RawFileNames = ["run1", "run2"],
        BiologicalConditionPerFile = new() { ["run1"] = "A", ["run2"] = "A" },
        ProteinQuantMatrix = new() { ["P1"] = new() { ["run1"] = 10, ["run2"] = 20 } },
        FilterRecordPerFile = new()
        {
            ["run1"] = Selected,
            ["run2"] = new ImportFilterRecord("other.orn", SearchEngines.Orion, ProteinFilterValues.Off,
                "group_q", HasPeptideLists: true, HasFragmentCounts: true),
        },
    };
}
