using System.Text.RegularExpressions;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.State;

/// <summary>
/// No message box opens on the desktop during the tests: the message switch (<see cref="AppMessageBox.Unattended"/>) is
/// on from the first test of the process to the last, and no test writes it. It is one value for the whole process,
/// so a test class that saved it before the first window existed, and put it back, put back "off" while other classes
/// were running, and their messages opened real boxes.
/// </summary>
[Collection(RunsAloneCollection.Name)] // runs whole test classes of its own and reads the shared message record
public sealed class UnattendedMessagesTests
{
    /// <summary>
    /// The switch is on, and still on after each test class that once saved it and put it back has been built, run and
    /// disposed: the Snapshot events tests, the persisted-number culture tests and the message service test of
    /// ScriptSafetyTests.
    /// </summary>
    [Fact]
    public void MessagesStayRecordedAfterTheClassesThatOnceRestoredTheSwitch()
    {
        var seen = new List<string> { $"at the start {AppMessageBox.Unattended}" };

        using (new SCPBrowser.Tests.Plot.Views.SnapshotEventsTests()) { }
        seen.Add($"after SnapshotEventsTests {AppMessageBox.Unattended}");

        var culture = new SCPBrowser.Tests.Views.PersistedNumberCultureTests();
        (culture as IDisposable)?.Dispose();
        seen.Add($"after PersistedNumberCultureTests {AppMessageBox.Unattended}");

        using (var safety = new ScriptSafetyTests())
            safety.UnattendedMessagesAreRecordedAndAnsweredWithTheDefaultButton();
        seen.Add($"after ScriptSafetyTests {AppMessageBox.Unattended}");

        Assert.True(seen.All(s => s.EndsWith(" True", StringComparison.Ordinal)),
            "Messages would open real boxes: the switch was " + string.Join("; ", seen) + ".");
    }

    // A write of the switch: the member, then one '=' that is not part of '=='.
    private static readonly Regex SwitchWrite = new(@"\bAppMessageBox\s*\.\s*Unattended\s*=(?!=)", RegexOptions.Compiled);

    /// <summary>
    /// Only the module initializer turns the switch on; no other file of the tests writes it, so no test can put back a
    /// value it saved. Comments are not read.
    /// </summary>
    [Fact]
    public void OnlyTheModuleInitializerWritesTheSwitch()
    {
        string root = TestsSourceFolder();
        string allowed = Path.Combine(root, "Infrastructure", "UnattendedMessages.cs");
        var writes = new List<string>();
        int files = 0;
        foreach (string file in Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(root, file);
            if (relative.StartsWith("bin" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                || relative.StartsWith("obj" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                continue;
            files++;
            if (string.Equals(file, allowed, StringComparison.OrdinalIgnoreCase))
                continue;
            string[] lines = File.ReadAllLines(file);
            for (int i = 0; i < lines.Length; i++)
            {
                int comment = lines[i].IndexOf("//", StringComparison.Ordinal);
                string code = comment >= 0 ? lines[i][..comment] : lines[i];
                if (SwitchWrite.IsMatch(code))
                    writes.Add($"{relative}:{i + 1}");
            }
        }

        Assert.True(files > 100, $"Only {files} source files found under {root}; the scan did not read the tests.");
        Assert.True(writes.Count == 0, "These lines write the message switch; only the module initializer may: " + string.Join(", ", writes));
        Assert.True(File.Exists(allowed), $"The module initializer is not at {allowed}.");
    }

    /// <summary>The folder of this test project's sources: the first folder above the test binary that holds its project file.</summary>
    private static string TestsSourceFolder()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder != null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "SCPBrowser.Tests.csproj")))
                return folder.FullName;
        throw new InvalidOperationException($"No SCPBrowser.Tests.csproj above {AppContext.BaseDirectory}.");
    }
}
