using System;
using System.Threading.Tasks;
using System.Windows;
using SCPBrowser.Services;

namespace SCPBrowser
{
    /// <summary>
    /// The one way data is deleted from a project (a condition, an import): only after a backup of the whole project has
    /// succeeded. What goes wrong is said here, with what the project holds then.
    /// </summary>
    internal static class BackedUpDelete
    {
        /// <summary>
        /// Backs the project at <paramref name="databasePath"/> up to <paramref name="backupPath"/>, then runs
        /// <paramref name="delete"/>, which must undo itself when it throws. Returns the backup's folder, or null when
        /// nothing was deleted; the user has then been told why.
        /// </summary>
        public static async Task<string?> RunAsync(string databasePath, string backupPath, Func<Task> delete, Func<Task>? afterBackup = null)
        {
            var backup = await new ProjectBackupService().CreateProjectBackupAsync(databasePath, backupPath);
            if (!backup.Success)
            {
                MessageBox.Show(
                    $"Backup failed; the delete was NOT performed.\n\n{backup.ErrorMessage}",
                    "Backup Failed", MessageBoxButton.OK, MessageBoxImage.Error);
                return null;
            }
            if (afterBackup != null)
                await afterBackup();
            try
            {
                await delete();
                return backup.BackupPath;
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    $"Backup succeeded at:\n{backup.BackupPath}\n\nBut the delete failed and was rolled back:\n{ex.Message}",
                    "Delete Failed (Backup OK)", MessageBoxButton.OK, MessageBoxImage.Error);
                return null;
            }
        }
    }
}
