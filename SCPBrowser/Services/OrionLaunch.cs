namespace SCPBrowser.Services
{
    /// <summary>
    /// Get Orion and Open Orion: Orion's program when Orion is installed for this user (<see cref="OrionInstall"/>), its
    /// download page when it is not. Both go through the shell-open helper (<see cref="AppShell"/>), which records the
    /// request and opens nothing while unattended, as in tests.
    /// </summary>
    public static class OrionLaunch
    {
        /// <summary>Orion's release page, where it is downloaded.</summary>
        public const string DownloadPage = "https://pcarvalho75.github.io/OrionDIA-releases/";

        /// <summary>What the action is called: Open Orion when Orion is installed, Get Orion when it is not.</summary>
        public static string Caption(bool installed) => installed ? "Open Orion" : "Get Orion";

        /// <summary>The action's explanation, for its tooltip.</summary>
        public static string Description(bool installed) => installed
            ? "Start Orion, the search engine whose results SCP Browser imports first."
            : "Orion is not installed on this computer. Open its download page; Orion is free for academic, " +
              "non-profit and government research and teaching.";

        /// <summary>What the action opens for the LocalApplicationData folder <paramref name="localAppData"/>.</summary>
        public static string Target(string? localAppData) =>
            OrionInstall.IsInstalled(localAppData) ? OrionInstall.DesktopProgram(localAppData!) : DownloadPage;

        /// <summary>Starts Orion, or opens its download page, through the shell.</summary>
        public static void Open(string? localAppData) => AppShell.Open(Target(localAppData));
    }
}
