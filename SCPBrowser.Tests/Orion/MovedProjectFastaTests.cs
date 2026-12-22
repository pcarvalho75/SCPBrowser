using System.Reflection;
using System.Windows.Controls;
using SCPBrowser.Controls;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Load;
using SCPBrowser.Tests.State;

namespace SCPBrowser.Tests.Orion;

/// <summary>
/// A project folder that was moved keeps its search database when the file sits in its imports folder, as the one an
/// Orion import brings: the protein coverage offers its proteins instead of saying the database is no longer on disk,
/// and the pipeline strip counts the FASTA.
/// </summary>
[Collection(TimingLogCollection.Name)] // serial with the other tests that open the main window
public sealed class MovedProjectFastaTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    [Fact]
    public async Task AMovedProjectFindsItsSearchDatabaseInItsImportsFolder()
    {
        string folder = TestData.NewScratchFolder("moved-project");
        string project = await LoadProject.CreateTwoPlateProjectAsync(folder);
        File.WriteAllText(Path.Combine(folder, "imports", OrnFixture.FastaName), OrnFixture.FastaText());
        // Where the project's folder was when the database came in.
        string recorded = Path.Combine(Path.GetTempPath(), "moved-away-" + Guid.NewGuid().ToString("N"), "imports", OrnFixture.FastaName);
        await new ProjectDatabaseService(project).SetSettingAsync("fasta_path", recorded);
        SqlitePools.Release(project);

        var (placeholder, strip) = await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                await LoadProject.OpenAsync(window, project);
                await (Task)typeof(MainWindow).GetMethod("InitializeProteinCoverageAsync", Private)!.Invoke(window, null)!;
                await (Task)typeof(MainWindow).GetMethod("UpdatePipelineStatusAsync", Private)!.Invoke(window, null)!;
                var coverage = ProjectWindow.Field<ProteinCoverageControl>(
                    ProjectWindow.Field<PeptideTicControl>(window, "PeptideTicTab"), "ProteinCoveragePanel");
                var text = (TextBlock)coverage.FindName("PlaceholderText");
                var status = ProjectWindow.Field<TextBlock>(window, "PipelineStatusText");
                string placeholder = text.Text;
                string strip = string.Concat(status.Inlines.Select(InlineText));
                return (placeholder, strip);
            }
            finally
            {
                window.Close();
            }
        });
        SqlitePools.Release(project);

        Assert.Equal("Select a protein and click Load to view sequence coverage.", placeholder);
        Assert.Contains("FASTA ✓", strip);
    }

    /// <summary>
    /// A second Orion result searched with the same database, imported into a project that was moved since the first: the
    /// database is there, so nothing is said to have been left out.
    /// </summary>
    [Fact]
    public async Task AMovedProjectKnowsItHasTheDatabaseOfTheNextOrionResult()
    {
        string folder = TestData.NewScratchFolder("moved-embedded"), before = Path.Combine(folder, "before"), after = Path.Combine(folder, "after");
        Directory.CreateDirectory(before);
        await new ProjectDatabaseService(Path.Combine(before, "project.db")).CreateProjectAsync("moved", "");
        string orn = Path.Combine(folder, "cells.orn");
        OrnFixture.Write(orn);
        Assert.Equal(EmbeddedFastaResult.Imported, (await EmbeddedFasta.ImportAsync(Path.Combine(before, "project.db"), orn)).Result);
        SqlitePools.Release(Path.Combine(before, "project.db"));
        Directory.Move(before, after);

        var outcome = await EmbeddedFasta.ImportAsync(Path.Combine(after, "project.db"), orn);
        SqlitePools.Release(Path.Combine(after, "project.db"));

        Assert.Equal(EmbeddedFastaResult.AlreadyThere, outcome.Result);
        Assert.Null(outcome.Message);
    }

    private static string InlineText(System.Windows.Documents.Inline inline) => inline switch
    {
        System.Windows.Documents.Run run => run.Text,
        System.Windows.Documents.Span span => string.Concat(span.Inlines.Select(InlineText)),
        _ => "",
    };
}
