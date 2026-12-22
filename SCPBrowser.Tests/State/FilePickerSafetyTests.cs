using System.Reflection;
using System.Text.RegularExpressions;
using System.Windows;
using Microsoft.Win32;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Load;

namespace SCPBrowser.Tests.State;

/// <summary>
/// No file or folder picker can open from a test or a script: every picker of the program goes through FilePicker,
/// which, while unattended, records the request and answers it with the calling flow's answer or as a cancel. One test
/// per kind of picker; a scan of the program's source finds no picker shown any other way.
/// </summary>
public sealed class FilePickerSafetyTests
{
    [Fact]
    public void AnOpenPickerIsRecordedAndOpensNothing()
    {
        var asked = new List<FilePicker.Request>();
        using var answer = FilePicker.AnswerWith(request => { asked.Add(request); return null; });
        var picker = new OpenFileDialog { Title = "Pick one", Filter = "Orion results (*.orn)|*.orn" };

        Assert.False(FilePicker.Show(picker));
        Assert.Equal([new FilePicker.Request("open", "Pick one", "Orion results (*.orn)|*.orn", "")], asked);
    }

    [Fact]
    public void ASavePickerTakesTheFlowsAnswer()
    {
        using var answer = FilePicker.AnswerWith(request => request.Kind == "save" ? @"C:\nowhere\out.csv" : null);
        var picker = new SaveFileDialog { Title = "Save", Filter = "CSV (*.csv)|*.csv", FileName = "out.csv" };

        Assert.True(FilePicker.Show(picker));
        Assert.Equal(@"C:\nowhere\out.csv", picker.FileName);
    }

    [Fact]
    public void AFolderPickerIsRecordedAndTakesTheFlowsAnswer()
    {
        var asked = new List<string>();
        using var answer = FilePicker.AnswerWith(request => { asked.Add(request.Kind); return @"C:\nowhere\run"; });
        var picker = new OpenFolderDialog { Title = "Run folder" };

        Assert.True(FilePicker.Show(picker));
        Assert.Equal(@"C:\nowhere\run", picker.FolderName);
        Assert.Equal(["folder"], asked);
    }

    [Fact]
    public void WithoutAnAnswerAPickerIsACancel()
    {
        Assert.False(FilePicker.Show(new OpenFileDialog { Title = "Nobody answers" }));
        Assert.False(FilePicker.Show(new SaveFileDialog { Title = "Nobody answers" }));
        Assert.False(FilePicker.Show(new OpenFolderDialog { Title = "Nobody answers" }));
    }

    /// <summary>
    /// Every picker the program builds is shown through FilePicker.Show: a picker built as "var x = new ...Dialog" (or by
    /// the import dialog's NewFilePicker) whose next use as a dialog is x.ShowDialog(...) would open a window in a test.
    /// </summary>
    [Fact]
    public void TheProgramShowsNoPickerOutsideTheHelper()
    {
        string root = ProgramSourceFolder();
        var built = new Regex(@"var (\w+) = (?:new (?:Microsoft\.Win32\.)?(?:OpenFileDialog|SaveFileDialog|OpenFolderDialog)\b|NewFilePicker\(\))");
        var anyPicker = new Regex(@"new (?:Microsoft\.Win32\.)?(?:OpenFileDialog|SaveFileDialog|OpenFolderDialog)\b");
        var bad = new List<string>();
        int pickers = 0;
        foreach (string file in Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(root, file);
            if (relative.StartsWith("bin" + Path.DirectorySeparatorChar) || relative.StartsWith("obj" + Path.DirectorySeparatorChar)
                || Path.GetFileName(file) == "FilePicker.cs")
                continue;
            string text = File.ReadAllText(file);
            var names = built.Matches(text);
            // A picker built any other way (a field, an argument) is not covered by this scan: flag it.
            int constructed = anyPicker.Matches(text).Count;
            int named = names.Count(m => m.Value.Contains("new ", StringComparison.Ordinal));
            if (relative.EndsWith("ImportParquetDialog.xaml.cs", StringComparison.Ordinal))
                constructed--;   // NewFilePicker's own "=> new OpenFileDialog", shown through FilePicker by its callers
            if (constructed != named)
                bad.Add($"{relative}: {constructed - named} picker(s) not built as 'var x = new ...'");
            foreach (Match m in names)
            {
                pickers++;
                string var = m.Groups[1].Value;
                var next = new Regex($@"FilePicker\.Show\({var}\b|\b{var}\.ShowDialog\(").Match(text, m.Index + m.Length);
                if (!next.Success || !next.Value.StartsWith("FilePicker", StringComparison.Ordinal))
                    bad.Add($"{relative}:{text[..m.Index].Count(c => c == '\n') + 1}: {var} is not shown through FilePicker.Show");
            }
        }

        Assert.True(pickers >= 24, $"Only {pickers} pickers found under {root}; the scan did not read the program.");
        Assert.True(bad.Count == 0, string.Join("\n", bad));
    }

    private static string ProgramSourceFolder()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder != null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "SCPBrowser", "SCPBrowser.csproj")))
                return Path.Combine(folder.FullName, "SCPBrowser");
        throw new InvalidOperationException($"No SCPBrowser/SCPBrowser.csproj above {AppContext.BaseDirectory}.");
    }
}

/// <summary>
/// A picker a test leaves unset opens nothing: an Orion result without a search database is imported through the
/// import dialog with the FASTA picker as the program has it, the question answered Yes; the picker is recorded and
/// answered as a cancel, and the import completes. The class runs alone: it reads the process-wide record of pickers.
/// </summary>
[Collection(RunsAloneCollection.Name)]
public sealed class UnsetPickerTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    [Fact]
    public async Task AFastaPickerLeftUnsetIsRecordedAndTheImportCompletes()
    {
        string folder = TestData.NewScratchFolder("unset-picker");
        string project = Path.Combine(folder, "project.db");
        await new ProjectDatabaseService(project).CreateProjectAsync("unset picker", "");
        await new PlateService(project).CreatePlateAsync(new PlateInfo { PlateName = "Plate 1" });
        SqlitePools.Release(project);
        string twin = Path.Combine(TestData.NewScratchFolder("unset-picker-file"), "twin.orn");
        OrnFixture.WriteTwin(twin);
        FilePicker.ClearRecorded();

        bool written = await Sta.RunAsync(async () =>
        {
            var dialog = new ImportParquetDialog(new ParquetDataService(project), new PlateService(project), folder);
            try
            {
                dialog.ShowMessage = (_, _, _, _) => MessageBoxResult.Yes;   // PickFasta left as the program has it
                await dialog.Loading;
                Assert.True(await LoadProject.UntilAsync(() => dialog.SelectedPlate != null), "The dialog did not load its plates.");
                await (Task)typeof(ImportParquetDialog).GetMethod("ValidateAndLoadParquetFileAsync", Private)!.Invoke(dialog, [twin])!;
                foreach (var run in dialog.RawFiles)
                    run.BiologicalCondition = "A";
                return await (Task<bool>)typeof(ImportParquetDialog).GetMethod("WriteImportAsync", Private)!.Invoke(dialog, [])!;
            }
            finally
            {
                dialog.Close();
            }
        });
        var asked = FilePicker.RecordedRequests.ToList();
        FilePicker.ClearRecorded();
        SqlitePools.Release(project);

        Assert.True(written);
        Assert.Contains(asked, request => request.Kind == "open" && request.Title == "Select Search Database FASTA File");
    }
}
