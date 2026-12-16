using BioTessera.Utilities;
using System;

namespace SCPBrowser.Services
{
    /// <summary>Names this copy of the program in texts meant for a paper.</summary>
    public static class ProgramName
    {
        /// <summary>
        /// "SCPBrowser 1.0.0.22 (build 93ad975)" in an installed release, whose number the installer hands over.
        /// A copy run from a folder has no release number, and says so instead of giving the file's, which never changes.
        /// </summary>
        public static string WithBuild(string? release = null)
        {
            release ??= Environment.GetEnvironmentVariable("ClickOnce_CurrentVersion");
            string build = BuildIdentity.Of(typeof(ProgramName).Assembly);
            return string.IsNullOrWhiteSpace(release) ? $"an unreleased SCPBrowser ({build})" : $"SCPBrowser {release} ({build})";
        }
    }
}
