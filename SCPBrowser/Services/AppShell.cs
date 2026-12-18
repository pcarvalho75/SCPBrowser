using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace SCPBrowser.Services
{
    /// <summary>Opens a file, folder or URL through Windows, or records the request while unattended.</summary>
    public static class AppShell
    {
        private static readonly object Gate = new();
        private static readonly List<string> Opens = new();

        /// <summary>The destinations requested while unattended since the last clear, oldest first.</summary>
        public static IReadOnlyList<string> RecordedOpens
        {
            get { lock (Gate) return Opens.ToArray(); }
        }

        public static void ClearRecorded()
        {
            lock (Gate) Opens.Clear();
        }

        public static void Open(string pathOrUrl) =>
            Open(pathOrUrl, static destination =>
                Process.Start(new ProcessStartInfo(destination) { UseShellExecute = true })?.Dispose());

        private static void Open(string pathOrUrl, Action<string> start)
        {
            if (AppMessageBox.Unattended)
            {
                lock (Gate) Opens.Add(pathOrUrl);
                return;
            }

            start(pathOrUrl);
        }
    }
}
