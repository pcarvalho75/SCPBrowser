using Microsoft.Data.Sqlite;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.State;

/// <summary>
/// A folder that looks like a backup is one: the copy takes the backup's name only when it is whole, and a copy that fails
/// leaves nothing behind, or says what it left.
/// </summary>
public sealed class ProjectBackupTests : IDisposable
{
    private readonly ScratchFolder _scratch = TestData.Scratch("projectbackup");

    public void Dispose() => _scratch.Dispose();

    private string Imports => Path.Combine(_scratch.Path, "study", "imports");

    private async Task<(string Project, string Backup)> ProjectAsync()
    {
        Directory.CreateDirectory(Path.Combine(Imports, "sub"));
        string project = Path.Combine(_scratch.Path, "study", "project.db");
        await new ProjectDatabaseService(project).CreateProjectAsync("study", "");
        File.WriteAllText(Path.Combine(Imports, "a.parquet"), "first");
        File.WriteAllText(Path.Combine(Imports, "b.parquet"), "second");
        File.WriteAllText(Path.Combine(Imports, "sub", "c.txt"), "third");
        return (project, new ProjectBackupService().BuildBackupPath(project, "before-delete-X"));
    }

    private string[] Folders() => Directory.GetDirectories(_scratch.Path).Select(Path.GetFileName).Order().ToArray()!;

    [Fact]
    public async Task ABackupHoldsTheProjectAndItsImportsUnderItsOwnName()
    {
        var (project, backup) = await ProjectAsync();

        var result = await new ProjectBackupService().CreateProjectBackupAsync(project, backup);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(["study", Path.GetFileName(backup)], Folders());
        Assert.Equal("study", (await new ProjectDatabaseService(Path.Combine(backup, "project.db")).GetProjectInfoAsync())?.ProjectName);
        Assert.Equal("second", File.ReadAllText(Path.Combine(backup, "imports", "b.parquet")));
        Assert.Equal("third", File.ReadAllText(Path.Combine(backup, "imports", "sub", "c.txt")));
        SqlitePools.Release(project, Path.Combine(backup, "project.db"));
    }

    [Fact]
    public async Task AFailedBackupLeavesNoFolder()
    {
        var (project, backup) = await ProjectAsync();

        BackupResult result;
        using (new FileStream(Path.Combine(Imports, "b.parquet"), FileMode.Open, FileAccess.Read, FileShare.None))   // cannot be copied
            result = await new ProjectBackupService().CreateProjectBackupAsync(project, backup);
        SqlitePools.Release(project);

        Assert.False(result.Success);
        Assert.Contains("b.parquet", result.ErrorMessage);
        Assert.Equal(["study"], Folders());
    }

    /// <summary>A leftover that cannot be removed (here, the copy of a read-only file) is named as no backup and has no backup's name.</summary>
    [Fact]
    public async Task ACopyThatCannotBeRemovedIsNamedAndDoesNotLookLikeABackup()
    {
        var (project, backup) = await ProjectAsync();
        File.SetAttributes(Path.Combine(Imports, "a.parquet"), FileAttributes.ReadOnly);

        BackupResult result;
        using (new FileStream(Path.Combine(Imports, "b.parquet"), FileMode.Open, FileAccess.Read, FileShare.None))
            result = await new ProjectBackupService().CreateProjectBackupAsync(project, backup);
        SqlitePools.Release(project);
        string left = backup + ".partial";
        bool stayed = File.Exists(Path.Combine(left, "imports", "a.parquet"));
        foreach (string file in Directory.GetFiles(_scratch.Path, "*.parquet", SearchOption.AllDirectories))
            File.SetAttributes(file, FileAttributes.Normal);

        Assert.False(result.Success);
        Assert.False(Directory.Exists(backup));
        Assert.True(stayed);
        Assert.Contains("It is not a backup and can be deleted by hand:\n" + left, result.ErrorMessage);
    }
}
