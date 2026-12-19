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
    // Match the record members across line breaks, including when a test uses a type alias.
    private static readonly Regex ProcessWideRead = new(
        @"\.\s*(?:RecordedMessages|RecordedOpens|RecordedRequests|ClearRecorded)\b|\.\s*Recorded\s*[+-]=",
        RegexOptions.Compiled);

    private static readonly Regex TypeWithBody = new(
        @"^[ \t]*(?:(?:public|internal|protected|private|sealed|abstract|static|partial|new|file)[ \t]+)*(?:class|struct|record(?:[ \t]+(?:class|struct))?)[ \t]+(?<name>\w+)[^{};]*\{",
        RegexOptions.Compiled | RegexOptions.Multiline);

    [Fact]
    public void OnlyTheClassesThatRunAloneReadTheProcessWideRecords()
    {
        // Both collections run with no other test beside them.
        foreach (var collection in new[] { typeof(TimingLogCollection), typeof(RunsAloneCollection) })
            Assert.True(collection.GetCustomAttribute<CollectionDefinitionAttribute>()?.DisableParallelization == true,
                $"{collection.Name} runs beside other tests.");

        // Look up the actual xUnit attribute on each type. A serial class only grants an exemption
        // to its own source, including when a different test class shares the file.
        var serialClasses = typeof(MessageRecordGuardTests).Assembly.GetTypes()
            .GroupBy(type => type.Name, StringComparer.Ordinal)
            .Where(group => group.Count() == 1 && UserSettingsKeptPerTestAttribute.RunsAlone(group.Single()))
            .Select(group => group.Key).ToHashSet(StringComparer.Ordinal);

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
            reads.AddRange(ParallelRecordReadLines(File.ReadAllLines(file), serialClasses.Contains)
                .Select(line => $"{relative}:{line}"));
        }

        Assert.True(files > 100, $"Only {files} source files found under {root}; the scan did not read the tests.");
        Assert.True(reads.Count == 0,
            "These lines read a process-wide record in a class that runs beside others; use TestMessages: " + string.Join(", ", reads));
    }

    private static IEnumerable<int> ParallelRecordReadLines(string[] lines, Func<string, bool> runsAlone)
    {
        var code = lines.Select(line =>
        {
            int comment = line.IndexOf("//", StringComparison.Ordinal);
            return comment >= 0 ? line[..comment] : line;
        }).ToArray();
        string source = string.Join(Environment.NewLine, code);
        int LineIndex(int offset) => source[..offset].Split(Environment.NewLine).Length - 1;

        // A positional record ending in a semicolon has no body to enter.
        var starts = TypeWithBody.Matches(source)
            .ToDictionary(match => LineIndex(match.Index), match => match.Groups["name"].Value);
        var owners = new Stack<(int Indent, bool RunsAlone)>();
        var serial = new bool[lines.Length];
        for (int i = 0; i < code.Length; i++)
        {
            string trimmed = code[i].TrimStart();
            int indent = code[i].Length - trimmed.Length;
            if (starts.TryGetValue(i, out var type) || trimmed.StartsWith('}'))
            {
                while (owners.TryPeek(out var owner) && indent <= owner.Indent)
                    owners.Pop();
            }
            if (type != null)
                owners.Push((indent, runsAlone(type)));
            serial[i] = owners.TryPeek(out var enclosing) && enclosing.RunsAlone;
            if (type != null && trimmed.TrimEnd().EndsWith('}'))
                owners.Pop();
        }


        foreach (Match read in ProcessWideRead.Matches(source))
        {
            int line = LineIndex(read.Index);
            if (!serial[line])
                yield return line + 1;
        }
    }

    [Fact]
    public void ASerialClassDoesNotExemptAParallelClassInTheSameSourceFile()
    {
        const string read = "AppMessageBox." + "RecordedMessages";
        string[] lines =
        [
            "[Collection(RunsAloneCollection.Name)]",
            "public class SerialReader",
            "{",
            $"    void Read() => _ = {read};",
            "}",
            "public class ParallelReader",
            "{",
            $"    void Read() => _ = {read};",
            "}",
        ];

        Assert.Equal([8], ParallelRecordReadLines(lines, name => name == "SerialReader").ToArray());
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
