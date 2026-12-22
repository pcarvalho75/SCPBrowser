using System.Collections.Specialized;
using System.Configuration;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.State;

/// <summary>
/// The program starts whatever state its settings file is in: a damaged file is set aside and named, one that only cannot
/// be read now is left where it is and the settings live in memory, and the settings of the version before are taken over
/// before any window reads one.
/// </summary>
public sealed class StartupSettingsTests : IDisposable
{
    private readonly string _folder = TestData.NewScratchFolder("startupsettings");
    private string UserConfig => Path.Combine(_folder, "user.config");

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// <summary>Settings with the program's marker, kept by a store the test controls.</summary>
    private sealed class TestSettings : ApplicationSettingsBase
    {
        [UserScopedSetting, DefaultSettingValue("True")]
        public bool UpgradeRequired { get => (bool)this[nameof(UpgradeRequired)]; set => this[nameof(UpgradeRequired)] = value; }

        [UserScopedSetting, DefaultSettingValue("0.1")]
        public double Threshold { get => (double)this[nameof(Threshold)]; set => this[nameof(Threshold)] = value; }
    }

    /// <summary>A store that holds a threshold of 0.5 for the version before, or fails every read.</summary>
    private sealed class Store(bool fails) : SettingsProvider, IApplicationSettingsProvider
    {
        private readonly Dictionary<string, object?> _values = new();
        public int Saves { get; private set; }
        public override string Name => "test store";
        public override string ApplicationName { get; set; } = "test";

        public override SettingsPropertyValueCollection GetPropertyValues(SettingsContext context, SettingsPropertyCollection collection)
        {
            if (fails)
                throw new ConfigurationErrorsException("no access", new UnauthorizedAccessException("no access"));
            var values = new SettingsPropertyValueCollection();
            foreach (SettingsProperty property in collection)
            {
                var value = new SettingsPropertyValue(property);
                if (_values.TryGetValue(property.Name, out object? kept))
                    value.SerializedValue = kept;
                value.IsDirty = false;
                values.Add(value);
            }
            return values;
        }

        public override void SetPropertyValues(SettingsContext context, SettingsPropertyValueCollection collection)
        {
            Saves++;
            foreach (SettingsPropertyValue value in collection)
                _values[value.Name] = value.SerializedValue;
        }

        public SettingsPropertyValue GetPreviousVersion(SettingsContext context, SettingsProperty property) => new(property);
        public void Reset(SettingsContext context) => _values.Clear();
        public void Upgrade(SettingsContext context, SettingsPropertyCollection properties) => _values["Threshold"] = "0.5";
    }

    private static (TestSettings Settings, Store Store) Settings(bool fails = false)
    {
        var settings = new TestSettings();
        var store = new Store(fails);
        store.Initialize(store.Name, new NameValueCollection());
        foreach (SettingsProperty property in settings.Properties)
            property.Provider = store;
        settings.Providers.Clear();
        settings.Providers.Add(store);
        return (settings, store);
    }

    private Configuration Open() => ConfigurationManager.OpenMappedExeConfiguration(new ExeConfigurationFileMap
    {
        ExeConfigFilename = Path.Combine(_folder, "program.config"),
        RoamingUserConfigFilename = Path.Combine(_folder, "roaming.config"),
        LocalUserConfigFilename = UserConfig,
    }, ConfigurationUserLevel.PerUserRoamingAndLocal);

    public static TheoryData<string> DamagedFiles => new()
    {
        new string((char)0, 2048),   // what a power cut during the save leaves
        "",
        """<?xml version="1.0" encoding="utf-8"?><configuration><userSettings><SCPBrowser.Sett""",
        """<configuration><configSections><sectionGroup name="userSettings"><section name="X" type="No.Such.Type, Nowhere"/></sectionGroup></configSections><userSettings><X/></userSettings></configuration>""",
    };

    [Theory]
    [MemberData(nameof(DamagedFiles))]
    public void ADamagedFileIsSetAsideAndNamedAndTheSettingsAreReadWithoutIt(string content)
    {
        File.WriteAllText(UserConfig, content);
        var (settings, _) = Settings();

        string? note = StartupSettings.Prepare(settings, Open);

        Assert.NotNull(note);
        Assert.Contains(UserConfig + StartupSettings.DamagedSuffix, note);
        Assert.Equal(content, File.ReadAllText(UserConfig + StartupSettings.DamagedSuffix));
        Assert.False(File.Exists(UserConfig));
        Assert.Equal(0.5, settings.Threshold);
    }

    [Fact]
    public void AFileInUseIsLeftWhereItIsAndTheSettingsLiveInMemory()
    {
        File.WriteAllText(UserConfig, "<configuration/>");
        var (settings, store) = Settings();

        string? note;
        using (File.Open(UserConfig, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            note = StartupSettings.Prepare(settings, Open);

        Assert.Contains("could not be read", note);
        Assert.True(File.Exists(UserConfig));
        Assert.Equal(0.1, settings.Threshold);
        settings.Threshold = 0.3;
        settings.Save();
        Assert.Equal(0.3, settings.Threshold);
        Assert.Equal(0, store.Saves);
    }

    [Fact]
    public void SettingsThatFailInAnyOtherWayLiveInMemoryToo()
    {
        var (settings, _) = Settings(fails: true);

        string? note = StartupSettings.Prepare(settings, Open);

        Assert.Contains("no access", note);
        Assert.Equal(0.1, settings.Threshold);
    }

    [Fact]
    public void AfterAnUpdateTheSettingsOfTheVersionBeforeAreTakenOverOnce()
    {
        var (settings, store) = Settings();

        Assert.Null(StartupSettings.Prepare(settings, Open));

        Assert.Equal(0.5, settings.Threshold);
        Assert.False(settings.UpgradeRequired);
        Assert.Equal(1, store.Saves);
        Assert.Null(StartupSettings.Prepare(settings, Open));
        Assert.Equal(1, store.Saves);
    }
}
