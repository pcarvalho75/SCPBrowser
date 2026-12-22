using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;

namespace SCPBrowser.Services
{
    /// <summary>
    /// Base class for all SQLite database services.
    /// Provides helper methods that eliminate repetitive connection/command boilerplate.
    /// </summary>
    public abstract class DatabaseServiceBase
    {
        protected readonly string _projectDbPath;

        protected DatabaseServiceBase(string projectDbPath)
        {
            _projectDbPath = projectDbPath;
        }

        protected string ConnectionString => ConnectionStringFor(_projectDbPath);

        /// <summary>
        /// The connection string of the SQLite database at <paramref name="path"/>, built with
        /// <see cref="SqliteConnectionStringBuilder"/> so that any path a folder can have (a semicolon, an equals sign,
        /// quotes) is the data source and nothing else. <paramref name="mode"/> and <paramref name="pooling"/> are set
        /// explicitly: read and write (creating the file when missing) and pooled, unless asked otherwise. The one way the
        /// program builds a connection string.
        /// </summary>
        public static string ConnectionStringFor(string path, SqliteOpenMode mode = SqliteOpenMode.ReadWriteCreate, bool pooling = true) =>
            new SqliteConnectionStringBuilder
            {
                DataSource = path,
                Mode = mode,
                Pooling = pooling,
            }.ToString();

        /// <summary>
        /// Closes the pooled connections of the database at <paramref name="path"/> (the path as the services were given it).
        /// A pooled connection keeps the file open for minutes after its last use, and until then neither the file nor its
        /// folder can be moved, renamed or deleted. A connection in use is closed when it is given back.
        /// </summary>
        public static void ReleaseFile(string path)
        {
            foreach (var mode in new[] { SqliteOpenMode.ReadWriteCreate, SqliteOpenMode.ReadOnly })
                using (var connection = new SqliteConnection(ConnectionStringFor(path, mode)))
                    SqliteConnection.ClearPool(connection);
        }

        /// <summary>The project database this service reads and writes.</summary>
        public string DatabasePath => _projectDbPath;

        /// <summary>
        /// Executes a non-query command (INSERT, UPDATE, DELETE, CREATE TABLE, etc.)
        /// Returns the number of rows affected.
        /// </summary>
        protected async Task<int> ExecuteNonQueryAsync(string sql, Action<SqliteCommand> paramSetup = null)
        {
            using (var connection = new SqliteConnection(ConnectionString))
            {
                await connection.OpenAsync();
                using (var command = connection.CreateCommand())
                {
                    command.CommandText = sql;
                    paramSetup?.Invoke(command);
                    return await command.ExecuteNonQueryAsync();
                }
            }
        }

        /// <summary>
        /// Executes a scalar query and returns the result cast to T.
        /// Returns defaultValue if the result is null or DBNull.
        /// </summary>
        protected async Task<T> ExecuteScalarAsync<T>(string sql, Action<SqliteCommand> paramSetup = null, T defaultValue = default)
        {
            using (var connection = new SqliteConnection(ConnectionString))
            {
                await connection.OpenAsync();
                using (var command = connection.CreateCommand())
                {
                    command.CommandText = sql;
                    paramSetup?.Invoke(command);
                    var result = await command.ExecuteScalarAsync();

                    if (result == null || result == DBNull.Value)
                        return defaultValue;

                    return (T)Convert.ChangeType(result, typeof(T));
                }
            }
        }

        /// <summary>
        /// Executes a query and maps each row to T using the provided mapper function.
        /// </summary>
        protected async Task<List<T>> QueryAsync<T>(string sql, Func<SqliteDataReader, T> mapper, Action<SqliteCommand> paramSetup = null)
        {
            var results = new List<T>();

            using (var connection = new SqliteConnection(ConnectionString))
            {
                await connection.OpenAsync();
                using (var command = connection.CreateCommand())
                {
                    command.CommandText = sql;
                    paramSetup?.Invoke(command);

                    using (var reader = await command.ExecuteReaderAsync())
                    {
                        while (await reader.ReadAsync())
                        {
                            results.Add(mapper(reader));
                        }
                    }
                }
            }

            return results;
        }

        /// <summary>
        /// Provides an open connection for complex operations (transactions, multiple commands, etc.)
        /// </summary>
        protected async Task WithConnectionAsync(Func<SqliteConnection, Task> action)
        {
            using (var connection = new SqliteConnection(ConnectionString))
            {
                await connection.OpenAsync();
                await action(connection);
            }
        }

        /// <summary>
        /// Provides an open connection and returns a result. For complex operations that need a return value.
        /// </summary>
        protected async Task<T> WithConnectionAsync<T>(Func<SqliteConnection, Task<T>> action)
        {
            using (var connection = new SqliteConnection(ConnectionString))
            {
                await connection.OpenAsync();
                return await action(connection);
            }
        }

        /// <summary>
        /// The column names of <paramref name="table"/> on <paramref name="connection"/>, compared without case as SQLite
        /// compares them; empty when the table does not exist. An error reading the schema reaches the caller.
        /// </summary>
        protected static async Task<HashSet<string>> TableColumnsAsync(SqliteConnection connection, string table)
        {
            var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using var command = connection.CreateCommand();
            command.CommandText = $"PRAGMA table_info({table})";
            using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                columns.Add(reader.GetString(1));
            return columns;
        }

        /// <summary>
        /// Adds <paramref name="column"/>, declared as <paramref name="declaration"/> (for example "REAL" or
        /// "INTEGER NOT NULL DEFAULT 1"), to <paramref name="table"/> when the table does not have it; a table that has it
        /// is left alone and nothing is written. The schema is read first, so a failure (a read-only or locked database,
        /// a full disk) is never taken for a column that is already there: it reaches the caller. A table that does not
        /// exist yet is left alone: its own CREATE declares the column. Returns whether the column was added.
        /// </summary>
        protected static async Task<bool> EnsureColumnAsync(SqliteConnection connection, string table, string column, string declaration)
        {
            var columns = await TableColumnsAsync(connection, table);
            if (columns.Count == 0 || columns.Contains(column))
                return false;
            using var alter = connection.CreateCommand();
            alter.CommandText = $"ALTER TABLE {table} ADD COLUMN {column} {declaration}";
            await alter.ExecuteNonQueryAsync();
            return true;
        }
    }
}
