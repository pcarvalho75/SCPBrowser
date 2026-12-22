using System;
using System.IO;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;

namespace SCPBrowser.Services
{
    /// <summary>
    /// Result of a project backup operation.
    /// </summary>
    public class BackupResult
    {
        public bool Success { get; set; }
        public string BackupPath { get; set; } = string.Empty;
        public long BytesCopied { get; set; }
        public string ErrorMessage { get; set; } = string.Empty;
    }

    /// <summary>
    /// Creates full snapshot copies of a project directory before destructive operations.
    /// A project consists of:
    ///   project.db   (SQLite, hot-backed up via SqliteConnection.BackupDatabase)
    ///   imports/     (parquet source files, recursively copied)
    /// Backups are written to a sibling folder next to the project:
    ///   {projectName}_backup_{timestamp}_{reason}/
    /// </summary>
    public class ProjectBackupService
    {
        /// <summary>The end of the name of a backup folder that is still being filled.</summary>
        private const string PartialSuffix = ".partial";

        /// <summary>
        /// Creates a complete copy of the project at the predetermined backup folder path.
        /// Caller builds the path via BuildBackupPath so the path the user saw in any
        /// confirmation UI matches the path actually used here. The copy is made in a folder of that name ending in
        /// ".partial" and takes the name only once it is whole, so a folder that looks like a backup is one. On failure the
        /// partial folder is removed; when that fails too, the error says which folder is left.
        /// </summary>
        public async Task<BackupResult> CreateProjectBackupAsync(string projectDbPath, string backupPath)
        {
            var result = new BackupResult { BackupPath = backupPath ?? string.Empty };
            string? partialPath = null;   // the folder being filled, once it exists

            try
            {
                if (string.IsNullOrWhiteSpace(projectDbPath) || !File.Exists(projectDbPath))
                {
                    result.ErrorMessage = $"Project database not found: {projectDbPath}";
                    return result;
                }

                string projectDir = Path.GetDirectoryName(projectDbPath) ?? string.Empty;
                if (string.IsNullOrEmpty(projectDir) || !Directory.Exists(projectDir))
                {
                    result.ErrorMessage = $"Project directory not found: {projectDir}";
                    return result;
                }

                if (string.IsNullOrWhiteSpace(backupPath))
                {
                    result.ErrorMessage = "Backup destination path is empty.";
                    return result;
                }

                string parentDir = Path.GetDirectoryName(backupPath) ?? string.Empty;
                if (string.IsNullOrEmpty(parentDir) || !Directory.Exists(parentDir))
                {
                    result.ErrorMessage = $"Backup parent directory not found: {parentDir}";
                    return result;
                }

                if (Directory.Exists(backupPath))
                {
                    result.ErrorMessage = $"Backup destination already exists: {backupPath}";
                    return result;
                }

                partialPath = backupPath + PartialSuffix;
                if (Directory.Exists(partialPath))
                    partialPath = $"{backupPath}{PartialSuffix}-{Guid.NewGuid():N}";
                Directory.CreateDirectory(partialPath);

                // 1. Hot-backup the SQLite database (works while connections are open).
                string backupDbPath = Path.Combine(partialPath, Path.GetFileName(projectDbPath));
                await Task.Run(() => BackupSqliteDatabase(projectDbPath, backupDbPath));
                long dbBytes = new FileInfo(backupDbPath).Length;

                // 2. Recursive copy of the imports folder, if it exists.
                string sourceImports = Path.Combine(projectDir, "imports");
                long importBytes = 0;
                if (Directory.Exists(sourceImports))
                {
                    string targetImports = Path.Combine(partialPath, "imports");
                    importBytes = await Task.Run(() => CopyDirectoryRecursive(sourceImports, targetImports));
                }

                Directory.Move(partialPath, backupPath);
                result.Success = true;
                result.BytesCopied = dbBytes + importBytes;
                return result;
            }
            catch (Exception ex)
            {
                result.ErrorMessage = ex.Message;
                if (partialPath != null && CleanupError(partialPath) is string left)
                    result.ErrorMessage += $"\n\nThe unfinished copy could not be removed either ({left}). It is not a backup and can be deleted by hand:\n{partialPath}";
                return result;
            }
        }

        /// <summary>
        /// Builds the backup folder path that should be used for a destructive operation
        /// happening NOW. The caller passes this same path to CreateProjectBackupAsync so
        /// any UI showing the destination matches the folder actually written.
        /// Returns empty string if the project paths can't be resolved.
        /// </summary>
        public string BuildBackupPath(string projectDbPath, string reason)
        {
            if (string.IsNullOrWhiteSpace(projectDbPath))
                return string.Empty;

            string projectDir = Path.GetDirectoryName(projectDbPath) ?? string.Empty;
            if (string.IsNullOrEmpty(projectDir))
                return string.Empty;

            string parentDir = Path.GetDirectoryName(projectDir) ?? string.Empty;
            if (string.IsNullOrEmpty(parentDir))
                return string.Empty;

            string projectName = Path.GetFileName(projectDir);
            string timestamp = DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss");
            string sanitizedReason = SanitizeForFileName(reason);

            string backupFolderName = string.IsNullOrEmpty(sanitizedReason)
                ? $"{projectName}_backup_{timestamp}"
                : $"{projectName}_backup_{timestamp}_{sanitizedReason}";

            return Path.Combine(parentDir, backupFolderName);
        }

        /// <summary>
        /// Estimates the on-disk size of the project (project.db + imports folder).
        /// Returns 0 on any IO error so the UI can fall back to "unknown".
        /// </summary>
        public async Task<long> EstimateProjectSizeAsync(string projectDbPath)
        {
            if (string.IsNullOrWhiteSpace(projectDbPath))
                return 0;

            return await Task.Run(() =>
            {
                try
                {
                    long total = 0;

                    if (File.Exists(projectDbPath))
                        total += new FileInfo(projectDbPath).Length;

                    string projectDir = Path.GetDirectoryName(projectDbPath) ?? string.Empty;
                    if (!string.IsNullOrEmpty(projectDir))
                    {
                        string importsDir = Path.Combine(projectDir, "imports");
                        if (Directory.Exists(importsDir))
                            total += DirectorySize(importsDir);
                    }

                    return total;
                }
                catch
                {
                    return 0L;
                }
            });
        }

        private static long DirectorySize(string dir)
        {
            long total = 0;
            foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                try { total += new FileInfo(f).Length; }
                catch { /* skip files we can't stat */ }
            }
            return total;
        }

        /// <summary>
        /// Copies a project database with SQLite's online backup: a consistent snapshot, also while another connection
        /// writes to it. With <paramref name="readOnlySource"/> the source is opened read-only, so the copy cannot change it.
        /// </summary>
        public static void BackupSqliteDatabase(string sourceDbPath, string destDbPath, bool readOnlySource = false)
        {
            using (var source = new SqliteConnection(readOnlySource
                ? DatabaseServiceBase.ConnectionStringFor(sourceDbPath, SqliteOpenMode.ReadOnly)
                : DatabaseServiceBase.ConnectionStringFor(sourceDbPath)))
            // The copy's connection is not pooled: a pooled one keeps the file open after its close, and the folder could then
            // be neither renamed nor removed.
            using (var dest = new SqliteConnection(DatabaseServiceBase.ConnectionStringFor(destDbPath, pooling: false)))
            {
                source.Open();
                dest.Open();
                source.BackupDatabase(dest);
            }
        }

        private static long CopyDirectoryRecursive(string sourceDir, string targetDir)
        {
            Directory.CreateDirectory(targetDir);
            long totalBytes = 0;

            foreach (var file in Directory.GetFiles(sourceDir))
            {
                string targetFile = Path.Combine(targetDir, Path.GetFileName(file));
                File.Copy(file, targetFile, overwrite: false);
                totalBytes += new FileInfo(targetFile).Length;
            }

            foreach (var subDir in Directory.GetDirectories(sourceDir))
            {
                string targetSubDir = Path.Combine(targetDir, Path.GetFileName(subDir));
                totalBytes += CopyDirectoryRecursive(subDir, targetSubDir);
            }

            return totalBytes;
        }

        /// <summary>Removes an unfinished backup folder; returns why it could not, or null when it is gone.</summary>
        private static string? CleanupError(string folder)
        {
            try
            {
                if (Directory.Exists(folder))
                    Directory.Delete(folder, recursive: true);
                return null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return ex.Message;
            }
        }

        private static string SanitizeForFileName(string input)
        {
            if (string.IsNullOrWhiteSpace(input))
                return string.Empty;

            var invalid = Path.GetInvalidFileNameChars();
            var chars = input.Trim().ToCharArray();
            for (int i = 0; i < chars.Length; i++)
            {
                if (Array.IndexOf(invalid, chars[i]) >= 0 || chars[i] == ' ')
                    chars[i] = '_';
            }

            string cleaned = new string(chars);
            const int maxLen = 80;
            if (cleaned.Length > maxLen)
                cleaned = cleaned.Substring(0, maxLen);

            return cleaned;
        }
    }
}
