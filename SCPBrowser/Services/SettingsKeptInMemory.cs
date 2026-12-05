using System;
using System.Collections.Concurrent;
using System.Collections.Specialized;
using System.Configuration;

namespace SCPBrowser.Services
{
    /// <summary>
    /// A store for the application's user settings that lives in memory for the life of the process. Installed, the
    /// settings start from their declared defaults, and Save, Reload, Reset and Upgrade never read or write the user.config
    /// file under the user's local application data. A scripted run installs it before its window exists, so a script
    /// neither changes the settings of the person whose machine it runs on nor depends on them.
    /// </summary>
    internal sealed class SettingsKeptInMemory : SettingsProvider, IApplicationSettingsProvider
    {
        private readonly ConcurrentDictionary<string, object?> _saved = new();

        public override string Name => nameof(SettingsKeptInMemory);

        public override string ApplicationName { get; set; } = "SCPBrowser";

        /// <summary>Makes this store the only one of <paramref name="settings"/>; values read before keep what they read.</summary>
        public static SettingsKeptInMemory Install(ApplicationSettingsBase settings)
        {
            ArgumentNullException.ThrowIfNull(settings);
            var store = new SettingsKeptInMemory();
            store.Initialize(store.Name, new NameValueCollection());
            foreach (SettingsProperty property in settings.Properties)
                property.Provider = store;
            // Save, Reload, Reset and Upgrade go through this list, so the file store must not stay in it.
            settings.Providers.Clear();
            settings.Providers.Add(store);
            return store;
        }

        public override SettingsPropertyValueCollection GetPropertyValues(SettingsContext context, SettingsPropertyCollection collection)
        {
            var values = new SettingsPropertyValueCollection();
            foreach (SettingsProperty property in collection)
            {
                var value = new SettingsPropertyValue(property);
                if (_saved.TryGetValue(property.Name, out var serialized))
                    value.SerializedValue = serialized;   // otherwise the declared default
                value.IsDirty = false;
                values.Add(value);
            }
            return values;
        }

        public override void SetPropertyValues(SettingsContext context, SettingsPropertyValueCollection collection)
        {
            foreach (SettingsPropertyValue value in collection)
            {
                _saved[value.Name] = value.SerializedValue;
                value.IsDirty = false;
            }
        }

        public SettingsPropertyValue GetPreviousVersion(SettingsContext context, SettingsProperty property) => new(property);

        public void Reset(SettingsContext context) => _saved.Clear();

        public void Upgrade(SettingsContext context, SettingsPropertyCollection properties) { }
    }
}
