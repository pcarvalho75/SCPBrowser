using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Plot
{
    /// <summary>
    /// Every k-means cluster the k box offers has a colour of its own, told apart from the others and from the grey of a
    /// point that is not selected; a cluster keeps its colour when k changes, and a project saved with more clusters than
    /// the box now offers still shows them.
    /// </summary>
    public class ClusterColourTests
    {
        private const BindingFlags Private = BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic;

        private static Dictionary<int, Color> Colours(int k) =>
            (Dictionary<int, Color>)typeof(PeptideTicControl).GetMethod("GenerateClusterColorMap", Private)!.Invoke(null, [k])!;

        /// <summary>CIE L*a*b* of a colour (D65), where a distance of about 2 is the least a person can see.</summary>
        private static double[] Lab(Color c)
        {
            static double Linear(byte v) => v / 255.0 <= 0.04045 ? v / 255.0 / 12.92 : Math.Pow((v / 255.0 + 0.055) / 1.055, 2.4);
            static double F(double t) => t > 0.008856 ? Math.Cbrt(t) : 7.787 * t + 16.0 / 116;
            double r = Linear(c.R), g = Linear(c.G), b = Linear(c.B);
            double x = F((0.4124 * r + 0.3576 * g + 0.1805 * b) / 0.95047), y = F(0.2126 * r + 0.7152 * g + 0.0722 * b), z = F((0.0193 * r + 0.1192 * g + 0.9505 * b) / 1.08883);
            return [116 * y - 16, 500 * (x - y), 200 * (y - z)];
        }

        private static double Distance(Color a, Color b) => Math.Sqrt(Lab(a).Zip(Lab(b), (p, q) => (p - q) * (p - q)).Sum());

        [Fact]
        public void EveryClusterTheBoxOffersIsToldApart()
        {
            int offered = Sta.Run(() => ((Xceed.Wpf.Toolkit.IntegerUpDown)new PeptideTicControl().FindName("KValueBox")).Maximum!.Value);
            var colours = Colours(offered);

            Assert.Equal(offered, colours.Count);
            for (int i = 0; i < offered; i++)
            {
                for (int j = i + 1; j < offered; j++)
                    Assert.True(Distance(colours[i], colours[j]) >= 15, $"clusters {i + 1} and {j + 1}: {colours[i]} and {colours[j]}, {Distance(colours[i], colours[j]):F1} apart");
                Assert.True(Distance(colours[i], Color.FromRgb(200, 200, 200)) >= 15, $"cluster {i + 1} looks like a point not selected");
            }
        }

        [Fact]
        public void AClusterKeepsItsColourWhateverK()
        {
            var many = Colours(30);
            foreach (int k in new[] { 1, 5, 12 })
                Assert.All(Colours(k), colour => Assert.Equal(many[colour.Key], colour.Value));
            // The first clusters of the figures made so far.
            Assert.Equal(new[] { "#FFE74C3C", "#FFE67E22", "#FFF1C40F", "#FF2ECC71", "#FF1ABC9C", "#FF3498DB" }, Enumerable.Range(0, 6).Select(i => many[i].ToString()));
        }

        [Fact]
        public void AProjectWithMoreClustersKeepsItsK_AndTheNextOneStartsWithTheUsualLimit()
        {
            var (stored, next, limit) = Sta.Run(() =>
            {
                var control = new PeptideTicControl();
                var box = (Xceed.Wpf.Toolkit.IntegerUpDown)control.FindName("KValueBox");
                void Show(int k) => typeof(PeptideTicControl).GetMethod("ShowK", Private)!.Invoke(control, [k]);
                Show(44);
                int? first = box.Value;
                Show(5);
                return (first, box.Value, box.Maximum);
            });
            Assert.Equal((44, 5, 30), (stored, next, limit));
        }
    }
}
