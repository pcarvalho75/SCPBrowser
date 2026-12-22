using System.Globalization;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Load;

namespace SCPBrowser.Tests.State;

/// <summary>
/// An export that writes a second file beside the one the user named asks before it replaces a file of that name; with
/// No, which is the answer nobody gives by accident, it writes neither.
/// </summary>
[Collection(TimingLogCollection.Name)] // serial with the other tests that open the main window
public sealed class SecondFileTests : IDisposable
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private readonly string _folder = TestData.NewScratchFolder("secondfile");

    public void Dispose()
    {
        SqlitePools.ReleaseFolder(_folder);
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private string Existing(string name)
    {
        string path = Path.Combine(_folder, name);
        File.WriteAllText(path, "edited by hand");
        return path;
    }

    private static void AssertAsked(IReadOnlyList<AppMessage> messages, string path)
    {
        var message = Assert.Single(messages);
        Assert.Equal("Replace File", message.Caption);
        Assert.Contains(path, message.Text);
        Assert.Equal(MessageBoxResult.No, message.Answer);
    }

    [Fact]
    public void OnlyAFileThatExistsIsAskedAbout()
    {
        string there = Existing("figure.svg");
        using var messages = TestMessages.Start();

        Assert.True(SecondFile.MayWrite(Path.Combine(_folder, "new.svg")));
        Assert.Empty(messages);
        Assert.False(SecondFile.MayWrite(there));
        AssertAsked(messages.ToList(), there);
    }

    [Fact]
    public void TheEvaluationReportKeepsATextFileOfItsName()
    {
        string notes = Existing("report.txt"), report = Path.Combine(_folder, "report.html");
        List<AppMessage> said = [];

        Sta.Run(() =>
        {
            var dialog = new ClassifierEvaluationDialog(new ProteomicsData());
            typeof(ClassifierEvaluationDialog).GetField("_report", Private)!.SetValue(dialog, new ClassifierEvaluationService.Report());
            using var messages = TestMessages.Start();
            using (FilePicker.AnswerWith(_ => report))
                typeof(ClassifierEvaluationDialog).GetMethod("SaveReport_Click", Private)!.Invoke(dialog, [null, new RoutedEventArgs()]);
            said = messages.ToList();
            dialog.Close();
        });

        AssertAsked(said, notes);
        Assert.Equal("edited by hand", File.ReadAllText(notes));
        Assert.False(File.Exists(report));
    }

    [Fact]
    public async Task TheDiagnosticsKeepAGenePresenceTableOfTheirName()
    {
        string project = await LoadProject.CreateTwoPlateProjectAsync(Directory.CreateDirectory(Path.Combine(_folder, "p")).FullName);
        string table = Existing("cells_GenePresence.tsv"), diagnostics = Path.Combine(_folder, "cells.tsv");
        List<AppMessage> said = [];

        await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                await LoadProject.OpenAsync(window, project);
                await ProjectWindow.Field<PeptideTicControl>(window, "PeptideTicTab").WhenChartIdleAsync();
                using var messages = TestMessages.Start();
                using (FilePicker.AnswerWith(_ => diagnostics))
                    typeof(MainWindow).GetMethod("PeptideTicTab_ExportDiagnosticsRequested", Private)!.Invoke(window, [null, EventArgs.Empty]);
                said = messages.ToList();
            }
            finally
            {
                window.Close();
            }
        });

        AssertAsked(said, table);
        Assert.Equal("edited by hand", File.ReadAllText(table));
        Assert.False(File.Exists(diagnostics));
    }

    /// <summary>The day of a plate is written in the calendar the project reads, whatever calendar the computer uses.</summary>
    [Fact]
    public void ThePlateDateIsWrittenInTheCommonCalendar()
    {
        string? written = null;
        Sta.Run(() =>
        {
            var saved = CultureInfo.CurrentCulture;
            try
            {
                var dialog = new NewPlateDialog();
                ProjectWindow.Field<TextBox>(dialog, "PlateNameTextBox").Text = "Plate 1";
                ProjectWindow.Field<DatePicker>(dialog, "RunDatePicker").SelectedDate = new DateTime(2026, 12, 21);
                CultureInfo.CurrentCulture = new CultureInfo("th-TH");
                // The plate is taken first; a dialog that was never shown then refuses its result.
                Assert.IsType<TargetInvocationException>(Record.Exception(() =>
                    typeof(NewPlateDialog).GetMethod("Create_Click", Private)!.Invoke(dialog, [null, new RoutedEventArgs()])));
                written = dialog.PlateInfo?.RunDate;
                dialog.Close();
            }
            finally
            {
                CultureInfo.CurrentCulture = saved;
            }
        });

        Assert.Equal("2026-12-21", written);   // 2569-12-21, before
    }

    /// <summary>
    /// A FASTA import runs off the window's thread: writing a whole proteome takes seconds, and the window answers meanwhile.
    /// </summary>
    [Fact]
    public async Task AFastaImportLeavesTheWindowFree()
    {
        string project = await LoadProject.CreateTwoPlateProjectAsync(Directory.CreateDirectory(Path.Combine(_folder, "p")).FullName);
        int windowThread = -1, importThread = -1;
        List<AppMessage> said = [];

        await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                await LoadProject.OpenAsync(window, project);
                await ProjectWindow.Field<PeptideTicControl>(window, "PeptideTicTab").WhenChartIdleAsync();
                windowThread = Environment.CurrentManagedThreadId;
                typeof(MainWindow).GetField("_importFasta", Private)!.SetValue(window, (Func<string, string, IProgress<string>, Task<FastaParserService.FastaImport>>)((_, _, _) =>
                {
                    importThread = Environment.CurrentManagedThreadId;
                    return Task.FromResult(new FastaParserService.FastaImport(7, []));
                }));
                using var messages = TestMessages.Start();
                await (Task)typeof(MainWindow).GetMethod("ImportFastaFileAsync", Private)!.Invoke(window, [Path.Combine(_folder, "db.fasta")])!;
                said = messages.ToList();
            }
            finally
            {
                window.Close();
            }
        });

        Assert.NotEqual(windowThread, importThread);
        Assert.Contains("7 protein annotations", Assert.Single(said).Text);
    }
}
