using SCPBrowser.Controls;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.State;

namespace SCPBrowser.Tests.Load;

/// <summary>
/// A project database is reached by its path whatever characters its folder name holds: every connection string is
/// built with SqliteConnectionStringBuilder, so a semicolon or an equals sign is part of the path, nothing else.
/// </summary>
[Collection(TimingLogCollection.Name)] // serial with the other tests that open the main window
public sealed class ConnectionStringTests : IDisposable
{
    private readonly string _folder = TestData.NewScratchFolder("connectionstring");

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public async Task AProjectInAFolderWhoseNameHoldsASemicolonOpensWithItsReference()
    {
        string folder = Path.Combine(_folder, "cells;2026=batch");
        Directory.CreateDirectory(folder);
        string project = await LoadProject.CreateTwoPlateProjectAsync(folder);

        int runs = -1, labels = -1;
        bool referenceLoaded = false;
        await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                await LoadProject.OpenAsync(window, project);
                await ProjectWindow.Field<PeptideTicControl>(window, "PeptideTicTab").WhenChartIdleAsync();
                runs = ProjectWindow.Field<MainControl>(window, "MainControlTab").AnalysisData!.RawFileNames.Count;
                referenceLoaded = ProjectWindow.Field<MainControl>(window, "MainControlTab").IsTranscriptomicDatabaseLoaded();
                labels = ProjectWindow.Field<ProjectSession>(window, "_session").Predictions?.Count ?? 0;
            }
            finally
            {
                window.Close();
            }
        });
        SqlitePools.Release(project);

        Assert.Equal(LoadProject.Runs, runs);
        Assert.True(referenceLoaded, "The project's reference was not read.");
        Assert.Equal(LoadProject.Runs, labels);
    }

    [Fact]
    public void ThePathIsTheDataSourceAndTheModeAndPoolingAreStated()
    {
        string path = @"C:\data\cells;Mode=Memory\project.db";

        var builder = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder(DatabaseServiceBase.ConnectionStringFor(path));
        Assert.Equal(path, builder.DataSource);
        Assert.Equal(Microsoft.Data.Sqlite.SqliteOpenMode.ReadWriteCreate, builder.Mode);
        Assert.True(builder.Pooling);

        var readOnly = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder(
            DatabaseServiceBase.ConnectionStringFor(path, Microsoft.Data.Sqlite.SqliteOpenMode.ReadOnly, pooling: false));
        Assert.Equal(path, readOnly.DataSource);
        Assert.Equal(Microsoft.Data.Sqlite.SqliteOpenMode.ReadOnly, readOnly.Mode);
        Assert.False(readOnly.Pooling);
    }
}
