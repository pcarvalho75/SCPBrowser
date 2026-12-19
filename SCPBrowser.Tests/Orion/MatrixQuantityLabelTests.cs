using System.Reflection;
using System.Windows.Controls;
using SCPBrowser.Controls;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Load;
using SCPBrowser.Tests.State;
using SCPBrowser.Tests.Views;

namespace SCPBrowser.Tests.Orion;

/// <summary>
/// The Protein Matrix of a project opened in the window says what its protein values are. The window builds its own
/// copy of the loaded data for that grid; the copy has to keep the quantity label, the identification filter and the
/// Parallax maps. A DIA-NN project still shows no protein-value label. The window is created hidden and never shown.
/// </summary>
[Collection(TimingLogCollection.Name)] // serial with the other tests that open the main window
public sealed class MatrixQuantityLabelTests : IDisposable
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    private readonly ScratchFolder _scratch = TestData.Scratch("matrixlabel");

    public void Dispose() => _scratch.Dispose();

    /// <summary>A project the main window opens: one plate, the protein cutoff at 0, and one import written as the import writes it.</summary>
    private async Task<(string Project, int Plate)> ProjectAsync(string name)
    {
        string folder = Path.Combine(_scratch.Path, name);
        Directory.CreateDirectory(Path.Combine(folder, "imports"));
        string project = Path.Combine(folder, "project.db");
        await new ProjectDatabaseService(project).CreateProjectAsync(name, "");
        await new ProjectDatabaseService(project).SetSettingAsync("ProteinCutoff", "0");
        int plate = await new PlateService(project).CreatePlateAsync(new PlateInfo { PlateName = "Plate 1" });
        return (project, plate);
    }

    /// <summary>Writes <paramref name="source"/> into the project's imports under <paramref name="fileName"/> and records the import.</summary>
    private static async Task ImportAsync(string project, int plate, string source, string fileName, IReadOnlyList<string> runs, string engine)
    {
        string target = Path.Combine(Path.GetDirectoryName(project)!, "imports", fileName);
        string staged = SearchResultFormat.FreeSiblingPath(target, ".importing");
        File.Copy(source, staged);
        var service = new ParquetDataService(project);
        await service.WriteImportAsync(
            new ParquetImportInfo
            {
                PlateId = plate, FileName = fileName, FileHash = service.CalculateFileHash(source), ImportTimestamp = DateTime.Now,
                CellCount = runs.Count, ColumnMappingJson = "{}", Engine = engine,
            },
            runs.Select(run => new RawFileInfo { RawFileName = run, PlateId = plate, BiologicalCondition = "A" }).ToList(),
            staged, replacedImportId: null, beforeCommit: () =>
            {
                File.Move(staged, target);
                return Task.CompletedTask;
            });
    }

    private sealed record MatrixView(string Status, string Label, string Filter, string Parallax);

    /// <summary>The matrix status, and the label, filter and Parallax line of the data the window gave the matrix.</summary>
    private static async Task<MatrixView> OpenedMatrixAsync(string project, string picture)
    {
        MatrixView view = null!;
        await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                await LoadProject.OpenAsync(window, project);
                var matrix = ProjectWindow.Field<ProteinMatrixControl>(window, "ProteinMatrixTab");
                var data = (ProteomicsData)typeof(ProteinMatrixControl).GetField("_currentData", Private)!.GetValue(matrix)!;
                string status = ((TextBlock)matrix.FindName("StatusText")).Text;
                await Renders.SaveAsync(matrix, picture, 1100, 420);
                view = new MatrixView(status, data.ProteinQuantityLabel, data.IdentificationFilter, data.DescribeParallax());
            }
            finally
            {
                window.Close();
            }
        });
        SqlitePools.Release(project);
        return view;
    }

    [Fact]
    public async Task AnOpenedFixtureProjectShowsTheProteinValuesInTheMatrixStatus()
    {
        var (project, plate) = await ProjectAsync("fixture");
        string source = Path.Combine(_scratch.Path, "cells.orn");
        OrnFixture.Write(source);
        await ImportAsync(project, plate, source, "cells.orn", OrnFixture.Runs, SearchEngines.Orion);
        var read = OrionResultReader.Read(source);
        SqlitePools.Release(project);

        MatrixView view = await OpenedMatrixAsync(project, "protein-matrix-open-orion");

        Assert.StartsWith("Orion protein-group quantity: ", read.ProteinQuantityLabel);
        Assert.Contains(" | Protein values: " + read.ProteinQuantityLabel, view.Status);
        Assert.Equal(read.ProteinQuantityLabel, view.Label);
        Assert.Equal(read.IdentificationFilter, view.Filter);
        Assert.Equal(read.DescribeParallax(), view.Parallax);
    }

    [Fact]
    public async Task AnOpenedDiannProjectShowsNoProteinValueLabel()
    {
        var (project, plate) = await ProjectAsync("diann");
        string report = Path.Combine(_scratch.Path, "report.parquet");
        await SyntheticReport.WriteAsync(report, [new("r1", "P1", "PEPTIDEA", 100), new("r2", "P1", "PEPTIDEA", 200)]);
        await ImportAsync(project, plate, report, "report.parquet", ["r1", "r2"], SearchEngines.DiaNn);
        SqlitePools.Release(project);

        MatrixView view = await OpenedMatrixAsync(project, "protein-matrix-open-diann");

        Assert.Equal("", view.Label);
        Assert.DoesNotContain("Protein values", view.Status);
        Assert.StartsWith("Displaying ", view.Status);
    }

    [Fact]
    public void AClassifierCopyKeepsTheQuantityLabelTheFilterAndTheParallaxMaps()
    {
        string orn = Path.Combine(_scratch.Path, "copy.orn");
        OrnFixture.Write(orn);
        var data = OrionResultReader.Read(orn);
        string group = data.ProteinQuantMatrix.Keys.First();

        var copy = CellTypeClassificationManager.WithoutProteinGroups(
            data, new HashSet<string>([group], StringComparer.Ordinal));

        Assert.NotSame(data, copy);
        Assert.DoesNotContain(group, copy.ProteinQuantMatrix.Keys);
        Assert.Equal(data.ProteinQuantityLabel, copy.ProteinQuantityLabel);
        Assert.Equal(data.IdentificationFilter, copy.IdentificationFilter);
        Assert.Equal(data.DescribeParallax(), copy.DescribeParallax());
    }
}
