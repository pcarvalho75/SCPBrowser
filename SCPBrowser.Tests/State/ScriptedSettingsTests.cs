using System.Configuration;
using System.Reflection;
using System.Text.Json;
using SCPBrowser.Tests.Infrastructure;
using Xunit.Abstractions;

namespace SCPBrowser.Tests.State;

/// <summary>A scripted run keeps the application's user settings in memory: it never writes a user.config.</summary>
public sealed class ScriptedSettingsTests(ITestOutputHelper output) : IDisposable
{
    private readonly string _folder = TestData.NewScratchFolder("scriptedsettings");

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// <summary>
    /// The store a scripted run installs, on a settings object of the program's own type that would otherwise use the
    /// user.config of this process: a value saved after the upgrade is read back, and that file is not created or changed.
    /// </summary>
    [Fact]
    public void InstalledStoreKeepsSavedValuesAndWritesNoFile()
    {
        Assembly program = typeof(App).Assembly;
        var settings = (ApplicationSettingsBase)Activator.CreateInstance(program.GetType("SCPBrowser.Settings", throwOnError: true)!, nonPublic: true)!;
        string file = ConfigurationManager.OpenExeConfiguration(ConfigurationUserLevel.PerUserRoamingAndLocal).FilePath;
        DateTime? before = File.Exists(file) ? File.GetLastWriteTimeUtc(file) : null;

        program.GetType("SCPBrowser.Services.SettingsKeptInMemory", throwOnError: true)!
            .GetMethod("Install", BindingFlags.Public | BindingFlags.Static)!.Invoke(null, [settings]);
        Assert.Equal(true, settings["UpgradeRequired"]);   // the declared default, not what a file says
        // What the window does on its first start (MainWindow's constructor), then a read of the store again.
        settings.Upgrade();
        settings["UpgradeRequired"] = false;
        settings.Save();
        settings.Reload();

        Assert.Equal(false, settings["UpgradeRequired"]);
        Assert.Equal(before, File.Exists(file) ? File.GetLastWriteTimeUtc(file) : null);
    }

    /// <summary>Every user.config of the program under the user's local application data, with its size and time.</summary>
    private static Dictionary<string, (long Length, DateTime Written)> ProgramUserConfigs()
    {
        var found = new Dictionary<string, (long, DateTime)>(StringComparer.OrdinalIgnoreCase);
        string root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        foreach (string company in Directory.EnumerateDirectories(root))
        {
            try
            {
                foreach (string app in Directory.EnumerateDirectories(company, "SCPBrowser*"))
                    foreach (string config in Directory.EnumerateFiles(app, "user.config", SearchOption.AllDirectories))
                        found[config] = (new FileInfo(config).Length, File.GetLastWriteTimeUtc(config));
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { }
        }
        return found;
    }

    /// <summary>
    /// The program started as a script starts it, from a copy of its folder that no run has used before (so nothing has
    /// written its settings yet and the window's first start would upgrade and save them): after the run no user.config of
    /// the program exists that did not before, and none changed. A program run elsewhere on the machine in the same
    /// seconds would show here too.
    /// </summary>
    [BenchmarkFact]   // copies the program's folder and starts it; opt-in, as every test over 10 s
    [Trait(TestCategory.Name, TestCategory.Slow)]
    public void ScriptedRunWritesNoUserConfig()
    {
        // Beside the test's own folder, so the copy runs from inside the working tree like every program the tests start.
        string copy = Path.Combine(Path.GetDirectoryName(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar))!,
            "scripted-settings-" + Guid.NewGuid().ToString("N"));
        try
        {
            foreach (string source in Directory.EnumerateFiles(AppContext.BaseDirectory, "*", SearchOption.AllDirectories))
            {
                string target = Path.Combine(copy, Path.GetRelativePath(AppContext.BaseDirectory, source));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(source, target);
            }
            string script = Path.Combine(_folder, "wait.json");
            File.WriteAllText(script, JsonSerializer.Serialize(new { timeLimitMinutes = 10, actions = new object[] { new { @do = "wait", value = 0 } } }));
            string dump = Path.Combine(_folder, "state.json");

            var before = ProgramUserConfigs();
            ChildProcess.Result result = ChildProcess.Run(Path.Combine(copy, "SCPBrowser.exe"), ["--script", script, "--dump", dump],
                TimeSpan.FromMinutes(12));   // a hang guard: the run ends in seconds
            var after = ProgramUserConfigs();
            output.WriteLine(result.Output);
            output.WriteLine(result.Errors);

            Assert.False(result.WindowSeen, "The scripted run showed a window on the desktop (it was killed at once).");
            Assert.False(result.TimedOut, "The scripted run did not end within 12 minutes.");
            Assert.Equal(0, result.ExitCode);
            Assert.True(File.Exists(dump), "No dump was written.");
            Assert.Empty(after.Keys.Except(before.Keys, StringComparer.OrdinalIgnoreCase));
            Assert.All(before, kv => Assert.Equal(kv.Value, after.GetValueOrDefault(kv.Key)));
        }
        finally
        {
            try { Directory.Delete(copy, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
