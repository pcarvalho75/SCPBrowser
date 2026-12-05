using System.Collections.Concurrent;
using System.Collections.Specialized;
using System.Configuration;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace SCPBrowser.Tests.Infrastructure;

/// <summary>
/// Keeps the application's user settings in memory for the life of the test process. The default store of
/// <c>Settings.Default</c> is one user.config file under the user's local application data, whose path depends only on
/// the test host executable, so every test process on the machine shares it: a process holding it makes another's first
/// settings read throw "being used by another process", and a value saved in one run is read by the next. A module
/// initializer swaps the store before any test code runs, so no control ever reads or writes that file, and each
/// process starts from the declared defaults.
/// </summary>
internal sealed class InMemorySettingsProvider : SettingsProvider, IApplicationSettingsProvider
{
    private readonly ConcurrentDictionary<string, object?> _saved = new();

    public override string Name => nameof(InMemorySettingsProvider);

    public override string ApplicationName { get; set; } = "SCPBrowser";

    [ModuleInitializer]
    internal static void Install()
    {
        var settings = (ApplicationSettingsBase)typeof(App).Assembly.GetType("SCPBrowser.Settings", throwOnError: true)!
            .GetProperty("Default", BindingFlags.Public | BindingFlags.Static)!.GetValue(null)!;
        var provider = new InMemorySettingsProvider();
        provider.Initialize(provider.Name, new NameValueCollection());

        foreach (SettingsProperty property in settings.Properties)
            property.Provider = provider;
        // Save, Reload, Reset and Upgrade go through this list, so the file store must not stay in it.
        settings.Providers.Clear();
        settings.Providers.Add(provider);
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

    /// <summary>Whether a value of <paramref name="name"/> has been saved in this process.</summary>
    internal bool HasSaved(string name) => _saved.ContainsKey(name);

    public SettingsPropertyValue GetPreviousVersion(SettingsContext context, SettingsProperty property) => new(property);

    public void Reset(SettingsContext context) => _saved.Clear();

    public void Upgrade(SettingsContext context, SettingsPropertyCollection properties) { }
}
