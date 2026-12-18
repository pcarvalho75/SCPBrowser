using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using SCPBrowser.Controls;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Load;
using SCPBrowser.Tests.State;

namespace SCPBrowser.Tests.Orion;

/// <summary>
/// After the import dialog writes an Orion import into the open project, the window's refresh after an import takes
/// the search database the result brought: the Protein Matrix has its protein names, the coverage offers its proteins
/// and the pipeline strip counts the FASTA, as after Import > Search Database (FASTA)....
/// </summary>
[Collection(TimingLogCollection.Name)] // serial with the other tests that open the main window
public sealed class OrionImportRefreshTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    [Fact]
    public async Task TheWindowTakesTheSearchDatabaseAnOrionImportBrought()
    {
        string folder = TestData.NewScratchFolder("orion-refresh");
        string project = Path.Combine(folder, "project.db");
        await new ProjectDatabaseService(project).CreateProjectAsync("orion refresh", "");
        await new PlateService(project).CreatePlateAsync(new PlateInfo { PlateName = "Plate 1" });
        SqlitePools.Release(project);
        string orn = Path.Combine(TestData.NewScratchFolder("orion-refresh-file"), "cells.orn");
        OrnFixture.Write(orn);

        var (annotations, placeholder, strip) = await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                await ProjectWindow.OpenAsync(window, project);

                // The import the dialog writes while the project is open (Yes to every question).
                var dialog = new ImportParquetDialog(new ParquetDataService(project), new PlateService(project), folder);
                try
                {
                    dialog.ShowMessage = (_, _, _, _) => MessageBoxResult.Yes;
                    await dialog.Loading;
                    Assert.True(await LoadProject.UntilAsync(() => dialog.SelectedPlate != null), "The dialog did not load its plates.");
                    await (Task)typeof(ImportParquetDialog).GetMethod("ValidateAndLoadParquetFileAsync", Private)!.Invoke(dialog, [orn])!;
                    foreach (var run in dialog.RawFiles)
                        run.BiologicalCondition = "A";
                    Assert.True(await (Task<bool>)typeof(ImportParquetDialog).GetMethod("WriteImportAsync", Private)!.Invoke(dialog, [])!);
                    // What the window does when the dialog closes on an import (ImportParquet_Click).
                    await (Task)typeof(MainWindow).GetMethod("RefreshAfterImportAsync", Private)!.Invoke(window, null)!;
                }
                finally
                {
                    dialog.Close();
                }

                var matrix = ProjectWindow.Field<ProteinMatrixControl>(window, "ProteinMatrixTab");
                int annotations = ((System.Collections.ICollection)typeof(ProteinMatrixControl)
                    .GetField("_proteinAnnotations", Private)!.GetValue(matrix)!).Count;
                var coverage = ProjectWindow.Field<ProteinCoverageControl>(
                    ProjectWindow.Field<PeptideTicControl>(window, "PeptideTicTab"), "ProteinCoveragePanel");
                string placeholder = ((TextBlock)coverage.FindName("PlaceholderText")).Text;
                var status = ProjectWindow.Field<TextBlock>(window, "PipelineStatusText");
                string strip = new System.Windows.Documents.TextRange(status.ContentStart, status.ContentEnd).Text;
                return (annotations, placeholder, strip);
            }
            finally
            {
                window.Close();
            }
        });
        SqlitePools.Release(project);

        Assert.Equal(4, annotations);
        Assert.Equal("Select a protein and click Load to view sequence coverage.", placeholder);
        Assert.Contains("FASTA ✓", strip);
    }
}
