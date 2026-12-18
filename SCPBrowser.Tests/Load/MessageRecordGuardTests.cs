using System.Reflection;
using System.Text.RegularExpressions;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.State;

namespace SCPBrowser.Tests.Load;

/// <summary>
/// The program's message record (<c>AppMessageBox.RecordedMessages</c>, its clear and its <c>Recorded</c> event) and its
/// record of shell opens (<c>AppShell.RecordedOpens</c> and its clear) are one each for the whole test process, and every
/// test shares one dispatcher. A test class that runs beside others and reads them takes in what the others raise, and a
/// clear empties theirs: an Excel import test once counted the Protein Matrix tests' "Apply Contaminants" error as its
/// own. So only the classes that run alone (the timing-log and runs-alone collections) read them; every other test reads
/// its own record (<see cref="TestMessages"/>).
/// </summary>
public sealed class MessageRecordGuardTests
{
    // A read of the process-wide records: the members, then not an identifier character (comments are not read).
    private static readonly Regex ProcessWideRead = new(
        @"\b(AppMessageBox\s*\.\s*(RecordedMessages|ClearRecorded|Recorded)|AppShell\s*\.\s*(RecordedOpens|ClearRecorded))\b",
        RegexOptions.Compiled);

    private static readonly string[] RunAlone =
        [$"[Collection({nameof(TimingLogCollection)}.Name)]", $"[Collection({nameof(RunsAloneCollection)}.Name)]"];

    [Fact]
    public void OnlyTheClassesThatRunAloneReadTheProcessWideRecords()
    {
        // Both collections run with no other test beside them.
        foreach (var collection in new[] { typeof(TimingLogCollection), typeof(RunsAloneCollection) })
            Assert.True(collection.GetCustomAttribute<CollectionDefinitionAttribute>()?.DisableParallelization == true,
                $"{collection.Name} runs beside other tests.");

        string root = TestsSourceFolder();
        string record = Path.Combine(root, "Infrastructure", "TestMessages.cs");
        var reads = new List<string>();
        int files = 0;
        foreach (string file in Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(root, file);
            if (relative.StartsWith("bin" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                || relative.StartsWith("obj" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                continue;
            files++;
            if (string.Equals(file, record, StringComparison.OrdinalIgnoreCase))
                continue;
            string[] lines = File.ReadAllLines(file);
            if (lines.Any(line => RunAlone.Any(attribute => line.TrimStart().StartsWith(attribute, StringComparison.Ordinal))))
                continue;
            for (int i = 0; i < lines.Length; i++)
            {
                int comment = lines[i].IndexOf("//", StringComparison.Ordinal);
                string code = comment >= 0 ? lines[i][..comment] : lines[i];
                if (ProcessWideRead.IsMatch(code))
                    reads.Add($"{relative}:{i + 1}");
            }
        }

        Assert.True(files > 100, $"Only {files} source files found under {root}; the scan did not read the tests.");
        Assert.True(reads.Count == 0,
            "These lines read a process-wide record in a class that runs beside others; use TestMessages: " + string.Join(", ", reads));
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
