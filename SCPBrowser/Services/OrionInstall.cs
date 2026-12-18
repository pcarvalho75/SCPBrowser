using System;
using System.IO;
using System.Security;

namespace SCPBrowser.Services
{
    /// <summary>
    /// Whether Orion is installed for this user. Orion's installer puts it in LocalApplicationData\OrionDIA, the same
    /// folder for every release, and its uninstaller removes that folder, so Orion is installed when the folder holds
    /// both Update.exe and current\OrionMS.Desktop.exe. Only those two files are looked for: nothing is started or
    /// downloaded, and neither Orion's settings or license folders nor the registry are read. A failure to look counts
    /// as not installed; nothing here throws.
    /// </summary>
    public static class OrionInstall
    {
        /// <summary>This user's LocalApplicationData folder, as Windows names it; null when it cannot be named.</summary>
        public static string? LocalAppData
        {
            get
            {
                try
                {
                    return Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                }
                catch (Exception ex) when (IsLookupFailure(ex))
                {
                    return null;
                }
            }
        }

        /// <summary>Whether Orion is installed in this user's LocalApplicationData folder.</summary>
        public static bool IsInstalled() => IsInstalled(LocalAppData);

        /// <summary>Whether Orion is installed under <paramref name="localAppData"/>, a LocalApplicationData folder.</summary>
        public static bool IsInstalled(string? localAppData)
        {
            if (string.IsNullOrWhiteSpace(localAppData))
                return false;
            try
            {
                return File.Exists(Path.Combine(InstallFolder(localAppData), "Update.exe"))
                    && File.Exists(DesktopProgram(localAppData));
            }
            catch (Exception ex) when (IsLookupFailure(ex))
            {
                return false;
            }
        }

        /// <summary>Orion's install folder under a LocalApplicationData folder.</summary>
        public static string InstallFolder(string localAppData) => Path.Combine(localAppData, "OrionDIA");

        /// <summary>Orion's program under a LocalApplicationData folder.</summary>
        public static string DesktopProgram(string localAppData) =>
            Path.Combine(InstallFolder(localAppData), "current", "OrionMS.Desktop.exe");

        private static bool IsLookupFailure(Exception ex) =>
            ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException
                or NotSupportedException or PlatformNotSupportedException;
    }
}
