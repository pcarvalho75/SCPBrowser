using Microsoft.Data.Sqlite;

namespace SCPBrowser.Tests.Infrastructure;

/// <summary>
/// Freeing the pool of the file a test made releases that file and nothing else: the pooled connections of another
/// test's file stay as they were.
/// </summary>
public class SqlitePoolsTests
{
    private static string NewDatabase(string folder, string name)
    {
        string path = Path.Combine(folder, name);
        foreach (string connectionString in new[] { $"Data Source={path}", $"Data Source={path};Mode=ReadOnly" })
        {
            // Opened and closed: the connection goes back to its pool and keeps the file open.
            using var connection = new SqliteConnection(connectionString);
            connection.Open();
            if (!connectionString.Contains("ReadOnly"))
            {
                using var command = connection.CreateCommand();
                command.CommandText = "CREATE TABLE t (x INTEGER)";
                command.ExecuteNonQuery();
            }
        }
        return path;
    }

    [Fact]
    public void ReleasingOneFileLetsItBeDeletedAndLeavesAnotherFilesPoolAlone()
    {
        string folder = TestData.NewScratchFolder("pools");
        string mine = NewDatabase(folder, "mine.db");
        string other = NewDatabase(folder, "other.db");

        SqlitePools.Release(mine);

        File.Delete(mine);
        Assert.False(File.Exists(mine));
        // The other file is still held by its pooled connections: nothing released them.
        Assert.Throws<IOException>(() => File.Delete(other));

        SqlitePools.ReleaseFolder(folder);
        File.Delete(other);
        Assert.False(File.Exists(other));
    }

    [Fact]
    public void RemovingAScratchFolderReleasesItsOwnDatabasesAndLeavesAnotherTestsPoolAlone()
    {
        string other = NewDatabase(TestData.NewScratchFolder("pools-other"), "other.db");
        string folder;
        using (var scratch = TestData.Scratch("pools-mine"))
        {
            folder = scratch.Path;
            NewDatabase(folder, "mine.db");
        }

        if (Environment.GetEnvironmentVariable(TestData.KeepScratchVariable) != "1")
            Assert.False(Directory.Exists(folder));
        // Another test's file is still held by its pooled connections: removing this folder did not clear every pool.
        Assert.Throws<IOException>(() => File.Delete(other));
        SqlitePools.Release(other);
    }
}
