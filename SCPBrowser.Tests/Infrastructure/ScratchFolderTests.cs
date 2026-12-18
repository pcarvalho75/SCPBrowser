using Microsoft.Data.Sqlite;

namespace SCPBrowser.Tests.Infrastructure;

/// <summary>
/// Scratch folders do not outlive the run: every one sits under the process's scratch root (removed when the process
/// exits), and one taken with <see cref="TestData.Scratch"/> is removed with its files when disposed, also when a pooled
/// SQLite connection still has a project in it open.
/// </summary>
public class ScratchFolderTests
{
    [Fact]
    public void EveryScratchFolderIsUnderTheProcessRoot()
    {
        string folder = TestData.NewScratchFolder("rooted");

        Assert.Equal(TestData.ScratchRoot, Path.GetDirectoryName(folder));
        Assert.StartsWith($"run-{Environment.ProcessId}-", Path.GetFileName(TestData.ScratchRoot));
        Directory.Delete(folder);
    }

    [Fact]
    public void ADisposedScratchFolderIsGoneWithItsFilesAndItsProject()
    {
        string path;
        using (var scratch = TestData.Scratch("disposed"))
        {
            path = scratch.Path;
            File.WriteAllText(Path.Combine(path, "note.txt"), "x");
            Directory.CreateDirectory(Path.Combine(path, "imports"));
            File.WriteAllText(Path.Combine(path, "imports", "report.parquet"), "x");
            // A project opened through the pool, which keeps the file open after the connection is closed.
            using (var connection = new SqliteConnection($"Data Source={Path.Combine(path, "project.db")}"))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = "CREATE TABLE t (x INTEGER)";
                command.ExecuteNonQuery();
            }
            Assert.True(Directory.Exists(path));
        }

        Assert.False(Directory.Exists(path), $"{path} was left behind");
    }
}
