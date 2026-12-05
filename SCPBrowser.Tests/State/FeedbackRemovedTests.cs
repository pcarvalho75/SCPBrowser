using System.Reflection;

namespace SCPBrowser.Tests.State;

public class FeedbackRemovedTests
{
    /// <summary>
    /// The app no longer posts feedback to an issue tracker: no service, no dialog, and no handler that could open one
    /// remain in the program.
    /// </summary>
    [Fact]
    public void ProgramHasNoFeedbackServiceDialogOrMenuHandler()
    {
        Assembly app = typeof(App).Assembly;

        string[] feedbackTypes = app.GetTypes()
            .Where(t => t.Name.Contains("Feedback", StringComparison.OrdinalIgnoreCase))
            .Select(t => t.FullName!)
            .ToArray();
        Assert.Empty(feedbackTypes);

        string[] handlers = typeof(MainWindow)
            .GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
            .Where(m => m.Name.Contains("Feedback", StringComparison.OrdinalIgnoreCase))
            .Select(m => m.Name)
            .ToArray();
        Assert.Empty(handlers);
    }
}
