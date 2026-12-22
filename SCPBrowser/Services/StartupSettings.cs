using System;
using System.Collections.Generic;
using System.Configuration;
using System.IO;
using System.Linq;

namespace SCPBrowser.Services
{
    /// <summary>
    /// The user settings before the first window reads them. A power cut or a full disk during a save can leave user.config
    /// empty or cut short, and from then on every read of any setting throws: the window could not be built, at any start.
    /// Here such a file is set aside, the settings of the version before are taken over, and settings that still cannot be
    /// read are kept in memory for this session, so the program always starts.
    /// </summary>
    public static class StartupSettings
    {
        /// <summary>What a damaged settings file is renamed to: its own name with this at the end.</summary>
        public const string DamagedSuffix = ".damaged";

        /// <summary>
        /// Makes <paramref name="settings"/> readable, taking over the settings of the version before after an update. Returns
        /// what the user has to know, or null when all is as it was left. Never throws for a file that cannot be read.
        /// </summary>
        public static string? Prepare(ApplicationSettingsBase settings) =>
            Prepare(settings, () => ConfigurationManager.OpenExeConfiguration(ConfigurationUserLevel.PerUserRoamingAndLocal));

        /// <summary>As <see cref="Prepare(ApplicationSettingsBase)"/>, with the settings files that <paramref name="openFiles"/> opens.</summary>
        public static string? Prepare(ApplicationSettingsBase settings, Func<Configuration> openFiles)
        {
            // The files first, through a configuration of their own: a first failure inside the settings themselves is
            // remembered by .NET for the life of the process.
            var setAside = new List<string>();
            Exception? failure = Read(() => ReadSections(openFiles()), setAside)
                              ?? Read(() => TakeOverAndRead(settings), setAside);
            if (failure != null)
            {
                SettingsKeptInMemory.Install(settings);
                return "Your settings could not be read, so SCP Browser starts with its default settings. Changes to them, the list of " +
                       $"recent projects included, are kept until you close the program only. Your projects are not affected.\n\n{failure.GetBaseException().Message}";
            }
            return setAside.Count == 0
                ? null
                : "The file with your settings was damaged, so SCP Browser starts with its default settings, or with those of the version " +
                  "before if there are any. The list of recent projects may be empty. Your projects are not affected.\n\n" +
                  $"The damaged file was kept as:\n{string.Join("\n", setAside)}";
        }

        /// <summary>
        /// Runs <paramref name="read"/>, setting aside each damaged file it stops at (added to <paramref name="setAside"/>) and
        /// running it again. Null when it ran to its end; otherwise the error of a file that is not damaged (in use, no
        /// access) or cannot be moved.
        /// </summary>
        private static Exception? Read(Action read, List<string> setAside)
        {
            while (true)
            {
                try
                {
                    read();
                    return null;
                }
                catch (ConfigurationErrorsException ex)
                {
                    if (!IsDamaged(ex) || !TrySetAside(ex.Filename, setAside))
                        return ex;
                }
            }
        }

        // A file that another process holds, or that may not be read, is whole: only its content makes it damaged.
        private static bool IsDamaged(Exception ex)
        {
            for (Exception? inner = ex; inner != null; inner = inner.InnerException)
                if (inner is IOException or UnauthorizedAccessException)
                    return false;
            return true;
        }

        private static bool TrySetAside(string? file, List<string> setAside)
        {
            if (string.IsNullOrEmpty(file) || !File.Exists(file))
                return false;
            try
            {
                string kept = file + DamagedSuffix;
                File.Move(file, kept, overwrite: true);
                setAside.Add(kept);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }

        // Each section is parsed when it is asked for, so a file whose damage is inside one is found here too.
        private static void ReadSections(Configuration configuration)
        {
            foreach (ConfigurationSectionGroup group in configuration.SectionGroups)
                foreach (string name in group.Sections.Keys.Cast<string>().ToList())
                    _ = group.Sections[name];
        }

        private static void TakeOverAndRead(ApplicationSettingsBase settings)
        {
            // After an update the settings live in a new folder: once, those of the version before are taken over.
            if (settings["UpgradeRequired"] is true)
            {
                settings.Upgrade();
                settings["UpgradeRequired"] = false;
                settings.Save();
            }
            foreach (SettingsProperty property in settings.Properties)
                _ = settings[property.Name];
        }
    }
}
