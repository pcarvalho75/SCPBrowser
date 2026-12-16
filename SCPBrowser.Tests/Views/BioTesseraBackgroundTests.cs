using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using BioTessera;
using BioTessera.Core.Enums;
using BioTessera.Core.Generation;
using BioTessera.GO;
using BioTessera.Publication;
using SCPBrowser.Services;
using SCPBrowser.Tests.Classification;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Load;
using SCPBrowser.Tests.State;

namespace SCPBrowser.Tests.Views;

/// <summary>
/// The BioTessera map tests a term against the same background whatever runs are selected: everything measured against
/// every annotated gene of the species, and a comparison against the proteins quantified in both groups. With the
/// project's own proteins as the background of a subset, the sample was nearly the whole background, no term was
/// enriched and the map was one grey tile. The GO database is a scratch one; its setting is process-wide, so this runs
/// with the other tests that change it or create the main window, never beside another test.
/// </summary>
[Collection(TimingLogCollection.Name)]
public sealed class BioTesseraBackgroundTests : IDisposable
{
    private const string GoDatabaseVariable = "BIOTESSERA_GO_DB";
    private const int SpeciesGenes = 1500;
    private const string SpeciesBackground = "Enrichment against every annotated gene of the species (1,500 genes)";
    private static readonly string[] Processes = ["process one", "process two", "process three"];

    private readonly string _folder = TestData.NewScratchFolder("mapbackground");
    private readonly string? _goDatabaseBefore = Environment.GetEnvironmentVariable(GoDatabaseVariable);

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(GoDatabaseVariable, _goDatabaseBefore);
        SqlitePools.ReleaseFolder(_folder);
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public async Task ASubsetOfTheRunsGivesTheSameTermsAndBackgroundAsAllOfThem()
    {
        string all = "", subset = "", methods = "";
        string[] allTerms = [], subsetTerms = [];
        GenerationResult? last = null;
        await WithProjectAsync(async (window, map) =>
        {
            map.GenerationCompleted += (_, result) => last = result;
            await DrawMapAsync(window);
            (all, allTerms) = (Status(map), Terms(map));

            await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "untickPlate", Plate = LoadProject.SecondPlate });
            await DrawMapAsync(window);
            (subset, subsetTerms) = (Status(map), Terms(map));
            methods = MethodsText.Create(last!.RunRecord!);
        });

        Assert.All(Processes, process => Assert.Contains(process, allTerms));
        Assert.Equal(allTerms, subsetTerms);
        Assert.Contains(SpeciesBackground, all);
        Assert.Contains(SpeciesBackground, subset);
        // The status line counts the runs ticked, not the runs of the condition the map selects by default.
        Assert.Contains($" tiles covering {LoadProject.Runs} runs in ", all);
        Assert.Contains($" tiles covering {LoadProject.Runs / 2} runs in ", subset);
        // The text for a paper names the runs each display used, counts as the status line does, and the exact build.
        Assert.Contains($"out of all {LoadProject.Runs / 2} runs.", methods);
        Assert.Contains("contained 1,500 genes in biological process", methods);
        Assert.Matches("^BioTessera build [0-9a-f]{7}, in an unreleased SCPBrowser \\(build [0-9a-f]{7}\\), generated the mosaic for Human ", methods);
        Assert.DoesNotContain(last!.Warnings, warning => warning.Contains("GO"));
    }

    [Theory]
    [InlineData("1.0.0.22", "^SCPBrowser 1\\.0\\.0\\.22 \\(build [0-9a-f]{7}\\)$")]
    [InlineData("", "^an unreleased SCPBrowser \\(build [0-9a-f]{7}\\)$")]
    public void TheProgramNamesItsReleaseAndBuild(string release, string expected) =>
        Assert.Matches(expected, ProgramName.WithBuild(release));

    [Fact]
    public async Task ALassoIsTestedAgainstTheProteinsQuantifiedInBothGroups()
    {
        string status = "";
        ViewMode mode = default;
        int selected = 0;
        await WithProjectAsync(async (window, map) =>
        {
            await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "showTab", Tab = "Explorer" });
            await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "setView", Mode = "PCA" });
            var explorer = ProjectWindow.Field<PeptideTicControl>(window, "PeptideTicTab");
            var plot = ProjectWindow.Field<ScatterPlotControl>(explorer, "ScatterPlot");
            // The even runs are class A: every third gene is three times higher in them, so the PCA keeps the two groups
            // apart and the comparison finds regulated proteins.
            var group = plot.DataPoints.Where(p => int.Parse(p.RunName[3..]) % 2 == 0).ToList();
            double left = group.Min(p => p.XScreen) - 3, right = group.Max(p => p.XScreen) + 3;
            double top = group.Min(p => p.YScreen) - 3, bottom = group.Max(p => p.YScreen) + 3;
            plot.SelectByLasso([new Point(left, top), new Point(right, top), new Point(right, bottom), new Point(left, bottom)]);
            selected = explorer.GetSelectedRunNames().Count;

            await DrawMapAsync(window);
            (status, mode) = (Status(map), map.CaptureSettings().Mode);
        });

        Assert.Equal(LoadProject.Runs / 2, selected);
        Assert.Equal(ViewMode.Differential, mode);
        Assert.Contains($"Enrichment against the {LoadProject.Genes} proteins quantified in both conditions", status);
    }

    /// <summary>Opens a two-plate project, with the scratch GO database in place, and hands over its window and map.</summary>
    private async Task WithProjectAsync(Func<MainWindow, ProteoMappingControl, Task> act)
    {
        string project = await LoadProject.CreateTwoPlateProjectAsync(_folder);
        string goDatabase = Path.Combine(_folder, "go-database.db");
        WriteGo(goDatabase);
        SqlitePools.Release(project, goDatabase);
        Environment.SetEnvironmentVariable(GoDatabaseVariable, goDatabase);
        await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "open", Project = project });
                await act(window, ProjectWindow.Field<ProteoMappingControl>(window, "BioTesseraTab"));
            }
            finally
            {
                window.Close();
            }
        });
    }

    /// <summary>
    /// A species of 1,500 genes. The project's 120 are in it: 90 of them in three processes of 30 genes each, which
    /// hold no other gene, and the rest only in the root, as the 1,380 genes the project does not detect.
    /// </summary>
    private static void WriteGo(string path)
    {
        const int human = 9606, root = 1;
        using var go = new GoDatabase(path);
        go.BeginTransaction();
        go.InsertGoTerm(root, "all processes", 0, false);
        go.InsertSpecies(human, "Human");
        for (int t = 0; t < Processes.Length; t++)
        {
            go.InsertGoTerm(root + 1 + t, Processes[t], 0, false);
            go.InsertGoTermParent(root + 1 + t, root);
            go.InsertAnnotation(human, root + 1 + t, 30);
        }
        for (int g = 0; g < SpeciesGenes; g++)
            go.InsertGeneAnnotation(human, TestProjects.Gene(g), g < 90 ? root + 1 + g / 30 : root);
        go.InsertAnnotation(human, root, SpeciesGenes);
        go.UpdateSpeciesAnnotationCount(human);
        go.SetDbInfo(GoDatabase.ParentRelationsKey, GoDatabase.ParentRelationsCurrent);
        go.CommitTransaction();
    }

    /// <summary>Draws the map of the runs selected now, through the method that showing the BioTessera tab calls.</summary>
    private static Task DrawMapAsync(MainWindow window) =>
        (Task)typeof(MainWindow).GetMethod("UpdateBioTesseraTabAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, null)!;

    private static string Status(ProteoMappingControl map) => ProjectWindow.Field<TextBlock>(map, "txtInfo").Text;

    /// <summary>The GO terms the map shows, in name order.</summary>
    private static string[] Terms(ProteoMappingControl map) =>
        map.Engine.Root!.Children.SelectMany(space => space.Children).Select(term => term.Name).Order(StringComparer.Ordinal).ToArray();
}
