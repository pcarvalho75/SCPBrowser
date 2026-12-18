using System.Reflection;
using System.Text.RegularExpressions;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.State;

[Collection(RunsAloneCollection.Name)]
public sealed class ShellOpenSafetyTests
{
    private static readonly Regex DirectShellAccess = new(
        @"\bProcess\s*\.\s*Start\b|\bUseShellExecute\s*=\s*true\b|\busing\s+(?:static\s+|\w+\s*=\s*)(?:global::)?System\s*\.\s*Diagnostics\s*\.\s*Process\s*;",
        RegexOptions.CultureInvariant);

    [Fact]
    public void UnattendedShellOpensAreRecordedWithoutStartingAProcess()
    {
        Assert.True(AppMessageBox.Unattended);
        var open = typeof(AppShell).GetMethod(nameof(AppShell.Open), BindingFlags.Static | BindingFlags.NonPublic)!
            .CreateDelegate<Action<string, Action<string>>>();
        string[] targets = ["C:/project/imports", "C:/project/report.html", "https://example.invalid/entry"];
        var started = new List<string>();

        AppShell.ClearRecorded();
        try
        {
            foreach (string target in targets)
                open(target, started.Add);

            Assert.Empty(started);
            Assert.Equal(targets, AppShell.RecordedOpens.ToArray());
            AppShell.ClearRecorded();
            Assert.Empty(AppShell.RecordedOpens);
        }
        finally
        {
            AppShell.ClearRecorded();
        }
    }

    [Fact]
    public void ProductShellOpensOnlyThroughTheSharedHelper()
    {
        DirectoryInfo? repository = new DirectoryInfo(AppContext.BaseDirectory);
        while (repository != null && !File.Exists(Path.Combine(repository.FullName, "SCPBrowser", "SCPBrowser.csproj")))
            repository = repository.Parent;

        Assert.NotNull(repository);
        string root = Path.Combine(repository.FullName, "SCPBrowser");
        string helper = Path.Combine("Services", "AppShell.cs");
        var bypasses = new List<string>();
        int scanned = 0;

        foreach (string file in Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(root, file);
            string topFolder = relative.Split(Path.DirectorySeparatorChar)[0];
            if (topFolder is "bin" or "obj" || relative == helper)
                continue;

            scanned++;
            string source = File.ReadAllText(file);
            foreach (Match match in DirectShellAccess.Matches(source))
            {
                int line = 1 + source[..match.Index].Count(c => c == '\n');
                bypasses.Add($"{relative}:{line}");
            }
        }

        Assert.True(scanned > 0, $"No product sources found under {root}.");
        Assert.True(bypasses.Count == 0, "Route these shell opens through AppShell: " + string.Join(", ", bypasses));
    }
}
