using System.Windows;
using System.Windows.Controls;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.State;

/// <summary>
/// The project and delete dialogs show all they hold, ask only for what they need, and close on Escape. Never shown.
/// </summary>
public sealed class DialogSizesTests : IDisposable
{
    private readonly string _folder = TestData.NewScratchFolder("dialogsizes");

    public void Dispose()
    {
        SqlitePools.ReleaseFolder(_folder);
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static T Named<T>(FrameworkElement owner, string name) where T : class => (T)owner.FindName(name);

    private static double Inside(double height) => height - SystemParameters.WindowCaptionHeight - 2 * SystemParameters.FixedFrameHorizontalBorderHeight;

    [Fact]
    public void AProjectWithoutADescriptionCanBeRenamedAndTheDialogShowsAllItHolds()
    {
        var (canSave, needed, available) = Sta.Run(() =>
        {
            var dialog = new EditProjectDialog("old", "");
            Named<TextBox>(dialog, "ProjectNameTextBox").Text = "new";
            bool save = Named<Button>(dialog, "SaveButton").IsEnabled;
            bool grows = dialog.SizeToContent == SizeToContent.Height;
            double height = dialog.Height, width = dialog.Width - 16;
            var content = Renders.TakeContent(dialog);
            content.Measure(new Size(width, double.PositiveInfinity));
            double need = content.DesiredSize.Height;
            Renders.Save(content, "edit-project", width, grows ? need : Inside(height));
            dialog.Close();
            return (save, need, grows ? double.PositiveInfinity : Inside(height));
        });

        Assert.True(canSave);
        Assert.True(needed <= available, $"the dialog needs {needed:0} px and has {available:0}");
    }

    [Fact]
    public void AConditionWithASpaceBehindItsNameCanBeDeletedAndEscapeCancels()
    {
        var (enabled, cancel, line) = Sta.Run(() =>
        {
            var dialog = new DeleteConditionConfirmationDialog("Control ", @"D:\project.db", new ConditionStats(), @"D:\backup", 2048);
            Named<TextBox>(dialog, "ConfirmationTextBox").Text = "Control ";
            var result = (Named<Button>(dialog, "DeleteButton").IsEnabled, Named<Button>(dialog, "CancelButton").IsCancel,
                Named<TextBlock>(dialog, "ConditionLine").Text);
            dialog.Close();
            return result;
        });

        Assert.True(enabled);
        Assert.True(cancel);
        Assert.Contains(@"'D:\'", line);
    }
}
