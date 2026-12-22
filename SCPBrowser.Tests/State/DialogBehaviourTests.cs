using System.Reflection;
using System.Reflection.PortableExecutable;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using SCPBrowser.Controls;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Views;

namespace SCPBrowser.Tests.State;

/// <summary>
/// The dialogs hold all they show at their smallest and first size, end their work when they are closed, export what
/// they showed, and pass on only labels that were checked. Built on the shared STA thread, never shown.
/// </summary>
public sealed class DialogBehaviourTests : IDisposable
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private readonly string _folder = TestData.NewScratchFolder("dialogs");

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// <summary>What a window of the given size leaves for its content.</summary>
    private static double Inside(double height) => height - SystemParameters.WindowCaptionHeight - 2 * SystemParameters.FixedFrameHorizontalBorderHeight;

    private static Rect Bounds(FrameworkElement element, FrameworkElement root) =>
        element.TransformToAncestor(root).TransformBounds(new Rect(element.RenderSize));

    private static void Click(object dialog, string handler) =>
        dialog.GetType().GetMethod(handler, Private)!.Invoke(dialog, [dialog, new RoutedEventArgs()]);

    /// <summary>The program is a window program: started from Windows it opens no console beside its window.</summary>
    [Fact]
    public void TheProgramIsAWindowProgram()
    {
        using var file = File.OpenRead(Path.Combine(AppContext.BaseDirectory, "SCPBrowser.exe"));
        using var image = new PEReader(file);
        Assert.Equal(Subsystem.WindowsGui, image.PEHeaders.PEHeader!.Subsystem);
    }

    [Fact]
    public void TheNewConditionDialogShowsAllOfItsContent()
    {
        var (needed, available) = Sta.Run(() =>
        {
            var dialog = new NewConditionDialog();
            bool growsWithContent = dialog.SizeToContent == SizeToContent.Height;
            double height = dialog.Height, width = dialog.Width;
            var content = Renders.TakeContent(dialog);
            content.Measure(new Size(width - 16, double.PositiveInfinity));
            double need = content.DesiredSize.Height;
            Renders.Save(content, "new-condition", width - 16, growsWithContent ? need : Inside(height));
            dialog.Close();
            return (need, growsWithContent ? double.PositiveInfinity : Inside(height));
        });

        Assert.True(needed <= available, $"the dialog needs {needed:0} px and has {available:0}");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheNewPlateDialogsButtonsAndTheRunAttachedNeverOverlap(bool smallest)
    {
        var (status, import, create, cancel, width) = Sta.Run(() =>
        {
            var dialog = new NewPlateDialog();
            double w = (smallest ? dialog.MinWidth : dialog.Width) - 16, h = Inside(smallest ? dialog.MinHeight : dialog.Height);
            var statusText = (TextBlock)dialog.FindName("CellenOneStatusText");
            var importButton = (Button)dialog.FindName("ImportCellenOneButton");
            var createButton = (Button)dialog.FindName("CreateButton");
            statusText.Text = "✓ 384 cells from 20250917_organoid_plate_07.Run";
            var root = Renders.TakeContent(dialog);
            Renders.Save(root, smallest ? "new-plate-smallest" : "new-plate", w, h);
            var cancelButton = ((StackPanel)createButton.Parent).Children.OfType<Button>().Last();
            var result = (Bounds(statusText, root), Bounds(importButton, root), Bounds(createButton, root), Bounds(cancelButton, root), w);
            dialog.Close();
            return result;
        });

        Assert.True(status.Width > 100 && status.Height > 5, "the run attached is not shown");
        Assert.False(status.IntersectsWith(create), "the run attached lies under Create Plate");
        Assert.False(status.IntersectsWith(import));
        Assert.False(import.IntersectsWith(create), "Import cellenONE data lies under Create Plate");
        Assert.True(cancel.Right <= width);
    }

    /// <summary>Three classes of twelve cells over 60 genes, each class high on its own third.</summary>
    private static ProteomicsData Cells()
    {
        var data = new ProteomicsData { BiologicalConditionPerFile = new(), ProteinQuantMatrix = new(), ProteinToGeneMap = new() };
        var runs = Enumerable.Range(0, 36).Select(i => $"cell{i:D2}").ToList();
        data.RawFileNames = runs;
        for (int i = 0; i < runs.Count; i++)
            data.BiologicalConditionPerFile[runs[i]] = "ABC"[i % 3].ToString();
        for (int g = 0; g < 60; g++)
        {
            data.ProteinToGeneMap[$"P{g:D3}"] = $"GENE{g}";
            data.ProteinQuantMatrix[$"P{g:D3}"] = runs.Select((run, i) => (run, i))
                .ToDictionary(r => r.run, r => 1000.0 + 13 * g + 7 * r.i + (g % 3 == r.i % 3 ? 4000 : 0));
        }
        return data;
    }

    private static T Named<T>(FrameworkElement owner, string name) where T : class => (T)owner.FindName(name);

    [Fact]
    public async Task ClosingTheBenchmarkDialogEndsTheBenchmarkAndTheWaitCursor()
    {
        var (cursorWhileRunning, cursorAfterClose, overlayAfterClose, finished) = await Sta.RunAsync(async () =>
        {
            var dialog = new ClassifierEvaluationDialog(Cells());
            Named<TextBox>(dialog, "RepeatsBox").Text = "300";
            Task run = dialog.RunBenchmarkAsync();
            var during = Mouse.OverrideCursor;
            dialog.Close();
            var after = Mouse.OverrideCursor;
            var overlay = Named<LoadingOverlay>(dialog, "Overlay").Visibility;
            await run;
            bool report = typeof(ClassifierEvaluationDialog).GetField("_report", Private)!.GetValue(dialog) != null;
            Mouse.OverrideCursor = null;
            return (during, after, overlay, report);
        });

        Assert.Same(Cursors.Wait, cursorWhileRunning);
        Assert.Null(cursorAfterClose);
        Assert.NotEqual(Visibility.Visible, overlayAfterClose);
        Assert.False(finished, "the benchmark went on to its end after its window was closed");
    }

    /// <summary>The numbers written beside the report hold the channel comparison only when the benchmark made one.</summary>
    [Theory]
    [InlineData(ClassifierMethods.Profile, false)]
    [InlineData(ClassifierMethods.QScore, true)]
    public async Task TheReportsNumbersHoldTheChannelsOnlyWhenTheyWereCompared(string method, bool channels)
    {
        string html = Path.Combine(_folder, "report.html");
        var (shown, comparison) = await Sta.RunAsync(async () =>
        {
            using var answer = FilePicker.AnswerWith(_ => html);
            var dialog = new ClassifierEvaluationDialog(Cells());
            dialog.PreselectScorer(method);
            Named<TextBox>(dialog, "RepeatsBox").Text = "1";
            Named<CheckBox>(dialog, "StabilityCheck").IsChecked = false;
            await dialog.RunBenchmarkAsync();
            Click(dialog, "SaveReport_Click");
            string text = Named<TextBox>(dialog, "ResultsBox").Text;
            var report = (ClassifierEvaluationService.Report)typeof(ClassifierEvaluationDialog).GetField("_report", Private)!.GetValue(dialog)!;
            dialog.Close();
            return (text, ClassifierEvaluationService.AnalyzeChannels(report).Trim());
        });

        string numbers = File.ReadAllText(Path.ChangeExtension(html, ".txt"));
        Assert.DoesNotContain("raw metrics captured", numbers);
        Assert.Equal(channels, shown.Contains(comparison));
        Assert.Equal(channels, numbers.Contains(comparison));
    }

    private async Task<T> WithReferenceDialogAsync<T>(Func<ParquetReferenceLabelDialog, Task<T>> act)
    {
        string report = Path.Combine(_folder, "reference.parquet");
        await SyntheticReport.WriteAsync(report, Enumerable.Range(0, 10).Select(i => new ReportRow($"r{i}", "P1", "PEPTIDEA", 10 + i)).ToList());
        return await Sta.RunAsync(async () =>
        {
            var dialog = new ParquetReferenceLabelDialog(report);
            await dialog.Loading;
            try
            {
                return await act(dialog);
            }
            finally
            {
                dialog.Close();
            }
        });
    }

    /// <summary>Build Reference; a dialog that was never shown cannot take its result, which comes after the labels.</summary>
    private static void Build(ParquetReferenceLabelDialog dialog)
    {
        try { Click(dialog, "Build_Click"); }
        catch (TargetInvocationException ex) when (ex.InnerException is InvalidOperationException) { }
    }

    [Fact]
    public async Task ACellTypeTypedWithASpaceBehindItIsTheSameType()
    {
        var types = await WithReferenceDialogAsync(dialog =>
        {
            for (int i = 0; i < 10; i++)
                dialog.AllRuns[i].CellTypeLabel = i % 2 == 0 ? "Neuron" : "Neuron ";
            Build(dialog);
            return Task.FromResult(dialog.RunCellTypeMap?.Values.Distinct().ToArray());
        });

        Assert.Equal(["Neuron"], types);
    }

    [Fact]
    public async Task ALabelClearedJustBeforeBuildReferenceIsNotPassedOn()
    {
        var (enabledBefore, map) = await WithReferenceDialogAsync(dialog =>
        {
            foreach (var run in dialog.AllRuns)
                run.CellTypeLabel = "Neuron";
            typeof(ParquetReferenceLabelDialog).GetMethod("ValidateBuildButton", Private)!.Invoke(dialog, null);
            bool enabled = Named<Button>(dialog, "BuildButton").IsEnabled;
            dialog.AllRuns[3].CellTypeLabel = "";
            Build(dialog);
            return Task.FromResult((enabled, dialog.RunCellTypeMap));
        });

        Assert.True(enabledBefore);
        Assert.Null(map);
    }

    [Fact]
    public async Task ClosingTheReferenceDialogDuringItsReadSaysNothing()
    {
        var (messages, faulted) = await Sta.RunAsync(async () =>
        {
            using var own = TestMessages.Start();
            var dialog = new ParquetReferenceLabelDialog(Path.Combine(_folder, "missing.parquet"));
            dialog.Close();
            await Task.WhenAny(dialog.Loading);
            return (own.Select(m => m.Text).ToArray(), dialog.Loading.IsFaulted);
        });

        Assert.Empty(messages);
        Assert.False(faulted);
    }

    /// <summary>A read that fails before the dialog is shown leaves it open, as a closed window cannot be shown.</summary>
    [Fact]
    public async Task AReadThatFailsBeforeTheReferenceDialogIsShownLeavesItToBeShown()
    {
        bool closed = await Sta.RunAsync(async () =>
        {
            bool closedEarly = false;
            var dialog = new ParquetReferenceLabelDialog(Path.Combine(_folder, "missing.parquet"));
            dialog.Closed += (_, _) => closedEarly = true;
            await Task.WhenAny(dialog.Loading);
            bool result = closedEarly;
            dialog.Close();
            return result;
        });

        Assert.False(closed);
    }
}
