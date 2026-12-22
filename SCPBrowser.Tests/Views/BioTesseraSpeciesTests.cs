using System.Reflection;
using System.Windows.Controls;
using BioTessera;
using BioTessera.GO;
using SCPBrowser.Services;
using SCPBrowser.Tests.Classification;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Load;
using SCPBrowser.Tests.State;

namespace SCPBrowser.Tests.Views;

/// <summary>
/// The GO terms given to BioTessera for proteins it knows by gene name only (a gene matrix has no other) are those of
/// the species BioTessera is set to, follow a change of species, and follow a new import into the GO database while the
/// program runs. A human project gets the terms it always got. The GO database is a scratch one; its setting is
/// process-wide, so this runs with the other tests that change it, never beside another test.
/// </summary>
[Collection(TimingLogCollection.Name)]
public sealed class BioTesseraSpeciesTests : IDisposable
{
    private const string GoDatabaseVariable = "BIOTESSERA_GO_DB";
    private const int Human = 9606, Mouse = 10090;
    private const string HumanTerm = "GO:0000002", MouseTerm = "GO:0000003", NewMouseTerm = "GO:0000004";

    private readonly string _folder = TestData.NewScratchFolder("mapspecies");
    private readonly string? _goDatabaseBefore = Environment.GetEnvironmentVariable(GoDatabaseVariable);
    private string GoDatabasePath => Path.Combine(_folder, "go-database.db");

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(GoDatabaseVariable, _goDatabaseBefore);
        SqlitePools.ReleaseFolder(_folder);
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// <summary>The project's 120 genes in human (one term, all of them) and, when asked, in mouse (another term, the first 40).</summary>
    private void WriteGo(bool withMouse)
    {
        using var go = new GoDatabase(GoDatabasePath);
        go.BeginTransaction();
        go.InsertGoTerm(1, "all processes", 0, false);
        foreach (int term in new[] { 2, 3, 4 })
        {
            go.InsertGoTerm(term, $"process {term}", 0, false);
            go.InsertGoTermParent(term, 1);
        }
        AddSpecies(go, Human, "Human", 2, LoadProject.Genes);
        if (withMouse)
            AddSpecies(go, Mouse, "Mouse", 3, 40);
        go.SetDbInfo(GoDatabase.ParentRelationsKey, GoDatabase.ParentRelationsCurrent);
        go.CommitTransaction();
    }

    private static void AddSpecies(GoDatabase go, int taxon, string name, int term, int genes)
    {
        go.InsertSpecies(taxon, name);
        for (int g = 0; g < genes; g++)
            go.InsertGeneAnnotation(taxon, TestProjects.Gene(g), term);
        go.InsertAnnotation(taxon, 1, genes);
        go.InsertAnnotation(taxon, term, genes);
        go.UpdateSpeciesAnnotationCount(taxon);
    }

    private async Task WithProjectAsync(bool withMouse, int savedSpecies, Func<MainWindow, ProteoMappingControl, Task> act)
    {
        string project = await LoadProject.CreateTwoPlateProjectAsync(_folder);
        WriteGo(withMouse);
        SqlitePools.Release(project, GoDatabasePath);
        Environment.SetEnvironmentVariable(GoDatabaseVariable, GoDatabasePath);
        await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                var map = ProjectWindow.Field<ProteoMappingControl>(window, "BioTesseraTab");
                await new ProjectDatabaseService(project).SaveBioTesseraSettingsAsync(map.CaptureSettings() with { TaxonId = savedSpecies });
                await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "open", Project = project });
                await act(window, map);
            }
            finally
            {
                window.Close();
            }
        });
    }

    private static Task CallAsync(MainWindow window, string method) =>
        (Task)typeof(MainWindow).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, null)!;

    /// <summary>The terms the map's proteins carry: each term with the number of proteins that have it.</summary>
    private static string Terms(ProteoMappingControl map) => string.Join(" ", map.Engine.LoadedProteins
        .SelectMany(p => p.GoTerms).GroupBy(t => t).OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => $"{g.Key}={g.Count()}"));

    private static void ChooseSpecies(ProteoMappingControl map, int taxon)
    {
        var list = ProjectWindow.Field<ComboBox>(map, "cmbSpecies");
        list.SelectedItem = list.Items.OfType<InstalledSpecies>().Single(s => s.TaxonId == taxon);
    }

    [Fact]
    public async Task AMouseProjectGetsMouseTerms()
    {
        string terms = "";
        await WithProjectAsync(withMouse: true, savedSpecies: Mouse, async (window, map) =>
        {
            await CallAsync(window, "UpdateBioTesseraTabAsync");
            terms = Terms(map);
        });

        Assert.Equal($"{MouseTerm}=40", terms);
    }

    [Fact]
    public async Task ChoosingAnotherSpeciesChangesTheTermsAtOnceAndBack()
    {
        string human = "", mouse = "", humanAgain = "";
        await WithProjectAsync(withMouse: true, savedSpecies: Human, async (window, map) =>
        {
            await CallAsync(window, "UpdateBioTesseraTabAsync");
            human = Terms(map);
            ChooseSpecies(map, Mouse);
            mouse = Terms(map);
            ChooseSpecies(map, Human);
            humanAgain = Terms(map);
        });

        Assert.Equal($"{HumanTerm}={LoadProject.Genes}", human);
        Assert.Equal($"{MouseTerm}=40", mouse);
        Assert.Equal(human, humanAgain);
    }

    [Fact]
    public async Task AnImportIntoTheGoDatabaseIsUsedWithoutARestart()
    {
        string before = "", after = "";
        int[] speciesBefore = [], speciesAfter = [];
        await WithProjectAsync(withMouse: false, savedSpecies: Mouse, async (window, map) =>
        {
            int[] Offered() => ProjectWindow.Field<ComboBox>(map, "cmbSpecies").Items.OfType<InstalledSpecies>().Select(s => s.TaxonId).Order().ToArray();
            await CallAsync(window, "UpdateBioTesseraTabAsync");
            (before, speciesBefore) = (Terms(map), Offered());

            // What the GO database manager does when a species is added, then the window it was opened from is active again.
            using (var go = new GoDatabase(GoDatabasePath))
            {
                go.BeginTransaction();
                AddSpecies(go, Mouse, "Mouse", 4, 25);
                go.CommitTransaction();
            }
            await CallAsync(window, "RefreshAfterGoDatabaseChangeAsync");
            speciesAfter = Offered();
            ChooseSpecies(map, Mouse);
            await CallAsync(window, "UpdateBioTesseraTabAsync");
            after = Terms(map);
        });

        Assert.Equal(new[] { Human }, speciesBefore);
        Assert.Equal($"{HumanTerm}={LoadProject.Genes}", before);   // mouse is not installed: the map falls back to human
        Assert.Equal(new[] { Human, Mouse }, speciesAfter);
        Assert.Equal($"{NewMouseTerm}=25", after);
    }
}
