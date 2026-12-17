using Microsoft.Data.Sqlite;
using SCPBrowser.Services;

namespace SCPBrowser.Tests.Infrastructure;

/// <summary>
/// Frees the pooled SQLite connections of the database files a test made, so the test can read, copy, reopen or delete
/// them. It leaves alone the pools of every other file: <see cref="SqliteConnection.ClearAllPools"/> also cleared the
/// pools of tests running at the same time, and could dispose a connection one of them was just taking from its pool or
/// giving back ("Cannot access a disposed object", sqlite3).
/// </summary>
public static class SqlitePools
{
    /// <summary>
    /// The connection strings the application and the tests pool a file under: the plain one and the read-only one as
    /// the tests write them, and the two the program builds (DatabaseServiceBase.ConnectionStringFor), each for the path
    /// as given and as a full path with either separator.
    /// </summary>
    private static IEnumerable<string> ConnectionStrings(string databasePath)
    {
        var spellings = new HashSet<string>(StringComparer.Ordinal) { databasePath };
        try
        {
            string full = Path.GetFullPath(databasePath);
            spellings.Add(full);
            spellings.Add(full.Replace('\\', '/'));
            spellings.Add(databasePath.Replace('/', '\\'));
            spellings.Add(databasePath.Replace('\\', '/'));
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { }
        foreach (string path in spellings)
        {
            yield return $"Data Source={path}";
            yield return $"Data Source={path};Mode=ReadOnly";
            yield return DatabaseServiceBase.ConnectionStringFor(path);
            yield return DatabaseServiceBase.ConnectionStringFor(path, SqliteOpenMode.ReadOnly);
        }
    }

    /// <summary>Frees the pooled connections of each of <paramref name="databasePaths"/>.</summary>
    public static void Release(params string[] databasePaths)
    {
        foreach (string databasePath in databasePaths)
        {
            if (string.IsNullOrEmpty(databasePath)) continue;
            foreach (string connectionString in ConnectionStrings(databasePath))
            {
                SqliteConnection connection;
                try
                {
                    connection = new SqliteConnection(connectionString);
                }
                catch (ArgumentException)
                {
                    continue;   // a path with a semicolon cannot be written plainly; nothing is pooled under that text
                }
                using (connection)
                    SqliteConnection.ClearPool(connection);
            }
        }
    }

    /// <summary>Frees the pooled connections of every database file in <paramref name="folder"/> and below it.</summary>
    public static void ReleaseFolder(string folder)
    {
        if (!Directory.Exists(folder)) return;
        Release(Directory.EnumerateFiles(folder, "*.db", SearchOption.AllDirectories).ToArray());
    }
}
