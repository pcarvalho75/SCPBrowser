using Microsoft.Data.Sqlite;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.State;

/// <summary>Project settings are read and written through one connection, and a group of them in one transaction.</summary>
[Collection(TimingLogCollection.Name)] // the timing log is one per process
public sealed class SettingsIoTests : IDisposable
{
    private readonly string _folder = TestData.NewScratchFolder("settingsio");

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static string[][] SettingsLines(string path) => File.ReadAllLines(path)
        .Where(l => l.Length > 0 && !l.StartsWith('#'))
        .Select(l => l.Split('\t'))
        .Where(f => f.Length >= 4 && f[1] == "settings")
        .ToArray();

    private static long Rows(string db)
    {
        using var connection = new SqliteConnection($"Data Source={db};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM project_settings";
        return (long)command.ExecuteScalar()!;
    }

    /// <summary>
    /// Saving the dimension-reduction settings opens one connection for all of its keys (one "settings" line in the
    /// timing log, "connections=1"), writes every key, and reads back as the same settings.
    /// </summary>
    [Fact]
    public async Task DimensionReductionSettingsAreSavedThroughOneConnection()
    {
        string db = Path.Combine(_folder, "project.db");
        var settings = DimensionReductionSettings.NewProjectDefaults();
        settings.UmapNeighbors = 23;
        settings.GuidedWeight = 0.125;
        string log = Path.Combine(_folder, "perf.log");

        PerfLog.Start(log);
        try
        {
            await settings.SaveAsync(new ProjectDatabaseService(db));
        }
        finally
        {
            PerfLog.Stop();
        }

        string[] line = Assert.Single(SettingsLines(log));
        long keys = Rows(db);
        Assert.Equal($"keys={keys} connections=1", line[3]);
        Assert.True(keys > 20, $"only {keys} keys were written");
        var read = await DimensionReductionSettings.LoadAsync(new ProjectDatabaseService(db));
        Assert.False(read.DiffersFrom(settings));
        Assert.Equal(23, read.UmapNeighbors);
    }

    /// <summary>One setting written or read opens one connection, the first call of a service included.</summary>
    [Fact]
    public async Task OneSettingIsOneConnection()
    {
        var service = new ProjectDatabaseService(Path.Combine(_folder, "single.db"));
        await service.SetSettingAsync("one", "1");
        long afterWrite = service.SettingsConnectionsOpened;
        string? read = await service.GetSettingAsync("one");

        Assert.Equal("1", read);
        Assert.Equal(1, afterWrite);
        Assert.Equal(2, service.SettingsConnectionsOpened);
    }

    /// <summary>A group of settings is one transaction: when one of them cannot be written, none of the group is.</summary>
    [Fact]
    public async Task AGroupThatFailsWritesNothing()
    {
        string db = Path.Combine(_folder, "group.db");
        var service = new ProjectDatabaseService(db);
        await service.SetSettingAsync("kept", "before");

        await Assert.ThrowsAnyAsync<Exception>(() => service.SetSettingsAsync(
        [
            new("kept", "after"),
            new("new", "value"),
            new("broken", null!),   // the column is NOT NULL
        ]));

        Assert.Equal("before", await service.GetSettingAsync("kept"));
        Assert.Null(await service.GetSettingAsync("new"));
    }

    /// <summary>
    /// A file that is not a database: the first settings call fails at its table check, and leaves no connection open
    /// (once the file's pool is freed, the file can be deleted; a connection left open would hold it).
    /// </summary>
    [Fact]
    public async Task ATableCheckThatFailsLeavesNoConnectionOpen()
    {
        string path = Path.Combine(_folder, "not-a-database.db");
        File.WriteAllText(path, new string('x', 8192));
        var service = new ProjectDatabaseService(path);

        await Assert.ThrowsAnyAsync<SqliteException>(() => service.GetSettingAsync("any"));
        await Assert.ThrowsAnyAsync<SqliteException>(() => service.SetSettingAsync("any", "value"));
        SqlitePools.Release(path);

        File.Delete(path);   // throws while a connection still holds the file
        Assert.False(File.Exists(path));
    }

    /// <summary>Saves that run at the same time on one service each log the one connection they opened.</summary>
    [Fact]
    public async Task ConcurrentSavesEachLogTheirOwnConnection()
    {
        var service = new ProjectDatabaseService(Path.Combine(_folder, "concurrent.db"));
        await service.SetSettingAsync("warm", "1");   // the table check happens here, not in the saves measured
        string log = Path.Combine(_folder, "concurrent.log");

        PerfLog.Start(log);
        try
        {
            await Task.WhenAll(Enumerable.Range(0, 6).Select(i => Task.Run(() =>
                service.SetSettingsAsync([new($"key{i}a", "1"), new($"key{i}b", "2")]))));
        }
        finally
        {
            PerfLog.Stop();
        }

        string[][] lines = SettingsLines(log);
        Assert.Equal(6, lines.Length);
        Assert.All(lines, l => Assert.Equal("keys=2 connections=1", l[3]));
    }
}
