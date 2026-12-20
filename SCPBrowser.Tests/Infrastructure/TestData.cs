namespace SCPBrowser.Tests.Infrastructure;

/// <summary>
/// Locates the read-only data folder named by the environment variable <c>SCPBROWSER_DATA</c>. The data never lives
/// in this repository. Tests that need it use <see cref="DataFactAttribute"/> or <see cref="DataTheoryAttribute"/>,
/// which skip with a message when the variable is unset or names a folder that does not exist.
/// Files in the data folder are frozen copies: copy a file into <see cref="NewScratchFolder"/> before anything that
/// could write to it (an SQLite project, for example), and never write into the data folder itself.
/// </summary>
public static class TestData
{
    public const string VariableName = "SCPBROWSER_DATA";

    /// <summary>The data folder, or null when the variable is unset or the folder does not exist.</summary>
    public static string? Root
    {
        get
        {
            string? value = Environment.GetEnvironmentVariable(VariableName);
            if (string.IsNullOrWhiteSpace(value)) return null;
            return Directory.Exists(value) ? value : null;
        }
    }

    /// <summary>Why data tests are skipped, or null when the data folder is available.</summary>
    public static string? SkipReason
    {
        get
        {
            string? value = Environment.GetEnvironmentVariable(VariableName);
            if (string.IsNullOrWhiteSpace(value))
                return $"Skipped: the environment variable {VariableName} is not set, so the test data folder cannot be found.";
            if (!Directory.Exists(value))
                return $"Skipped: {VariableName} names the folder '{value}', which does not exist.";
            return null;
        }
    }

    /// <summary>Full path of a file or folder inside the data folder. Throws when the data folder is unavailable.</summary>
    public static string PathOf(params string[] parts)
    {
        string root = Root ?? throw new InvalidOperationException(SkipReason);
        return Path.Combine([root, .. parts]);
    }

    /// <summary>
    /// Full path of a file inside the data folder that must exist. A missing file fails the test with its path, so a
    /// renamed or deleted data file is never mistaken for a pass.
    /// </summary>
    public static string RequireFile(params string[] parts)
    {
        string path = PathOf(parts);
        if (!File.Exists(path))
            throw new FileNotFoundException($"Test data file not found: {path}", path);
        return path;
    }

    /// <summary>Set to 1 to keep the scratch folders of a run, for a look at what a failed test left.</summary>
    public const string KeepScratchVariable = "SCPBROWSER_KEEP_SCRATCH";

    // Every scratch folder of this test process sits under one folder, removed when the process exits, so a run leaves
    // none behind however its tests end.
    private static readonly Lazy<string> RunScratchRoot = new(() =>
    {
        string root = Path.Combine(Path.GetTempPath(), "SCPBrowser.Tests", $"run-{Environment.ProcessId}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        AppDomain.CurrentDomain.ProcessExit += (_, _) => DeleteScratch(root);
        return root;
    }, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>The folder this test process puts its scratch folders in; removed when the process exits.</summary>
    public static string ScratchRoot => RunScratchRoot.Value;

    /// <summary>
    /// A new empty folder for copies and outputs of one test, under <see cref="ScratchRoot"/>: it is removed when the
    /// test process exits. A test that writes much should use <see cref="Scratch"/>, which removes it at once.
    /// </summary>
    public static string NewScratchFolder(string label)
    {
        string path = Path.Combine(ScratchRoot, $"{label}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    /// <summary>A new empty scratch folder that is removed when the result is disposed.</summary>
    public static ScratchFolder Scratch(string label) => new(NewScratchFolder(label));

    /// <summary>
    /// Removes a scratch folder and what is in it, after closing the pooled SQLite connections of the databases in it;
    /// kept when <see cref="KeepScratchVariable"/> is 1. A file another process still holds is left. Only this folder's
    /// pools are cleared: clearing every pool also disposed connections that tests running at the same time were taking
    /// from their pools ("Cannot access a disposed object", sqlite3).
    /// </summary>
    public static void DeleteScratch(string path)
    {
        if (Environment.GetEnvironmentVariable(KeepScratchVariable) == "1" || !Directory.Exists(path))
            return;
        SqlitePools.ReleaseFolder(path);
        try { Directory.Delete(path, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

/// <summary>A scratch folder of one test (<see cref="TestData.Scratch"/>), removed with what it holds when disposed.</summary>
public sealed class ScratchFolder(string path) : IDisposable
{
    public string Path { get; } = path;

    public void Dispose() => TestData.DeleteScratch(Path);
}

/// <summary>
/// A benchmark that takes minutes: it needs the data folder and runs only when the environment variable
/// <c>SCPBROWSER_BENCHMARK</c> is 1, so ordinary and gate runs skip it with a message.
/// </summary>
public sealed class BenchmarkFactAttribute : FactAttribute
{
    public const string VariableName = "SCPBROWSER_BENCHMARK";

    public BenchmarkFactAttribute()
    {
        if (TestData.SkipReason is string reason)
            Skip = reason;
        else if (Environment.GetEnvironmentVariable(VariableName) != "1")
            Skip = $"Skipped: a benchmark of several minutes; set {VariableName}=1 to run it.";
    }
}

/// <summary>The theory form of <see cref="BenchmarkFactAttribute"/>: needs the data folder and SCPBROWSER_BENCHMARK=1.</summary>
public sealed class BenchmarkTheoryAttribute : TheoryAttribute
{
    public BenchmarkTheoryAttribute()
    {
        if (TestData.SkipReason is string reason)
            Skip = reason;
        else if (Environment.GetEnvironmentVariable(BenchmarkFactAttribute.VariableName) != "1")
            Skip = $"Skipped: a benchmark of several minutes; set {BenchmarkFactAttribute.VariableName}=1 to run it.";
    }
}

/// <summary>A fact that needs the data folder; it is skipped with a message when <c>SCPBROWSER_DATA</c> is unset.</summary>
public sealed class DataFactAttribute : FactAttribute
{
    public DataFactAttribute()
    {
        string? reason = TestData.SkipReason;
        if (reason != null) Skip = reason;
    }
}

/// <summary>A theory that needs the data folder; it is skipped with a message when <c>SCPBROWSER_DATA</c> is unset.</summary>
public sealed class DataTheoryAttribute : TheoryAttribute
{
    public DataTheoryAttribute()
    {
        string? reason = TestData.SkipReason;
        if (reason != null) Skip = reason;
    }
}
