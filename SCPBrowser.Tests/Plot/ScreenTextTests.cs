using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using SCPBrowser.Controls;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Plot
{
    /// <summary>
    /// The Explorer's screen text carries no long dash: the hover of a classified cell puts a comma between its type and
    /// its confidence, and the tooltips of the Explorer's controls write ranges as "3 to 5".
    /// </summary>
    public class ScreenTextTests
    {
        private static bool HasLongDash(string text) => text.Contains('\u2013') || text.Contains('\u2014');

        [Fact]
        public void HoverOfAClassifiedCell_PutsACommaBetweenTypeAndConfidence()
        {
            string text = Sta.Run(() =>
            {
                var plot = new ScatterPlotControl();
                plot.Measure(new Size(800, 600));
                plot.Arrange(new Rect(0, 0, 800, 600));
                plot.UpdateLayout();
                var point = new DataPoint
                {
                    RunName = "run00",
                    XScreen = 100,
                    YScreen = 100,
                    PredictedCellType = "T1",
                    FullPrediction = new CellTypePredictionResult { TopCellType = "T1", Confidence = 0.0482, ScorerMethod = ClassifierMethods.Profile },
                };
                typeof(ScatterPlotControl).GetMethod("ShowHoverEffectAndTooltip", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(plot, [point, new Point(100, 100)]);
                return ((TextBlock)plot.FindName("TooltipText")).Text;
            });

            Assert.Contains("Cell Type: T1, decision margin 0.048", text);
            Assert.False(HasLongDash(text), text);
        }

        [Fact]
        public void ExplorerTooltips_HaveNoLongDash()
        {
            var tips = Sta.Run(() =>
            {
                var found = new List<string>();
                void Walk(object node)
                {
                    if (node is FrameworkElement element && element.ToolTip is string tip)
                        found.Add(tip);
                    if (node is DependencyObject d)
                        foreach (object child in LogicalTreeHelper.GetChildren(d))
                            Walk(child);
                }
                Walk(new PeptideTicControl());
                return found;
            });

            Assert.NotEmpty(tips);
            Assert.All(tips, tip => Assert.False(HasLongDash(tip), tip));
        }
    }
}
