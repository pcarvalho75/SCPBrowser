using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

namespace SCPBrowser.Controls
{
    public partial class PieChartControl : UserControl
    {
        public PieChartControl()
        {
            InitializeComponent();
            SizeChanged += PieChartControl_SizeChanged;
        }

        private Dictionary<string, int> _currentCounts;
        private Dictionary<string, Color> _currentColorMap;

        public void UpdateDistribution(Dictionary<string, int> counts, Dictionary<string, Color> colorMap)
        {
            _currentCounts = counts;
            _currentColorMap = colorMap;
            DrawPie();
        }

        public void Clear()
        {
            _currentCounts = null;
            _currentColorMap = null;
            PieCanvas.Children.Clear();
        }

        private void PieChartControl_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (_currentCounts != null && _currentColorMap != null)
            {
                DrawPie();
            }
        }

        private void DrawPie()
        {
            PieCanvas.Children.Clear();

            if (_currentCounts == null || _currentCounts.Count == 0 || _currentColorMap == null)
                return;

            double canvasWidth = PieCanvas.ActualWidth;
            double canvasHeight = PieCanvas.ActualHeight;

            if (canvasWidth < 20 || canvasHeight < 20)
                return;

            // Calculate pie dimensions - fit to available space with padding
            double padding = 10;
            double diameter = Math.Min(canvasWidth, canvasHeight) - (padding * 2);
            double radius = diameter / 2;
            double centerX = canvasWidth / 2;
            double centerY = canvasHeight / 2;

            int total = _currentCounts.Values.Sum();
            if (total == 0)
                return;

            // A class without a cell has no slice; every other class has one.
            var classes = _currentCounts.Where(k => k.Value > 0).OrderBy(k => k.Key).ToList();
            double[] sweeps = SweepAngles(classes.Select(k => k.Value).ToList(), SmallestSweep(radius), out bool[] widened);

            double startAngle = -90; // Start from top

            for (int i = 0; i < classes.Count; i++)
            {
                string category = classes[i].Key;
                int count = classes[i].Value;
                double percentage = (double)count / total;

                // Get color from color map, or use gray for unknown
                Color sliceColor = _currentColorMap.TryGetValue(category, out var color)
                    ? color
                    : Color.FromRgb(180, 180, 180);

                // Create pie slice
                var slice = CreatePieSlice(centerX, centerY, radius, startAngle, sweeps[i], sliceColor);

                // Add tooltip: the count and the share are always the real ones, also of a slice drawn wider.
                string share = percentage < 0.0005 ? "under 0.1%" : percentage.ToString("P1");
                string tooltipText = $"{category}\n{count} cells ({share})";
                if (widened[i])
                {
                    tooltipText += "\nDrawn wider than its share, so that it can be seen";
                    // The white outline would cover most of a slice this narrow; its neighbours' outlines set it apart.
                    slice.Stroke = null;
                }
                slice.ToolTip = new ToolTip
                {
                    Content = tooltipText,
                    FontSize = 11
                };

                PieCanvas.Children.Add(slice);
                startAngle += sweeps[i];
            }
        }

        /// <summary>The narrowest a slice is drawn, measured along the rim of the pie.</summary>
        private const double SmallestRimWidth = 2.5;

        private static double SmallestSweep(double radius) => SmallestRimWidth / radius * 180 / Math.PI;

        /// <summary>
        /// The angle each class is drawn with, in degrees; together they are the whole circle. A class too small to be
        /// seen gets <paramref name="smallest"/> degrees, and the other classes share what is left in proportion to their
        /// cells. With very many classes the smallest angle is reduced, so that slices drawn wider never take more than a
        /// quarter of the circle. Without a small class every angle is the class's exact share.
        /// </summary>
        /// <param name="counts">The cells of each class, all above zero.</param>
        /// <param name="widened">Which classes are drawn wider than their share.</param>
        public static double[] SweepAngles(IReadOnlyList<int> counts, double smallest, out bool[] widened)
        {
            smallest = Math.Min(smallest, 90.0 / Math.Max(1, counts.Count));
            var sweeps = new double[counts.Count];
            widened = new bool[counts.Count];
            bool changed = true;
            // Widening one class narrows the others, which may bring the next one under the smallest angle.
            while (changed)
            {
                changed = false;
                double left = 360, leftCells = 0;
                for (int i = 0; i < counts.Count; i++)
                {
                    if (widened[i]) left -= smallest;
                    else leftCells += counts[i];
                }
                for (int i = 0; i < counts.Count; i++)
                {
                    sweeps[i] = widened[i] ? smallest : counts[i] / leftCells * left;
                    if (sweeps[i] < smallest)
                        widened[i] = changed = true;
                }
            }
            return sweeps;
        }

        private Path CreatePieSlice(double centerX, double centerY, double radius,
            double startAngle, double sweepAngle, Color fillColor)
        {
            // One class is the whole pie: an arc from a point back to itself draws nothing, so this is an ellipse.
            if (sweepAngle >= 359.999)
            {
                return new Path
                {
                    Data = new EllipseGeometry(new Point(centerX, centerY), radius, radius),
                    Fill = new SolidColorBrush(fillColor),
                    Stroke = new SolidColorBrush(Colors.White),
                    StrokeThickness = 1,
                    Cursor = Cursors.Hand
                };
            }

            // Convert angles to radians
            double startRad = startAngle * Math.PI / 180;
            double endRad = (startAngle + sweepAngle) * Math.PI / 180;

            // Calculate start and end points
            double startX = centerX + radius * Math.Cos(startRad);
            double startY = centerY + radius * Math.Sin(startRad);
            double endX = centerX + radius * Math.Cos(endRad);
            double endY = centerY + radius * Math.Sin(endRad);

            // Determine if this is a large arc (> 180 degrees)
            bool isLargeArc = sweepAngle > 180;

            // Build the path
            var pathFigure = new PathFigure
            {
                StartPoint = new Point(centerX, centerY),
                IsClosed = true
            };

            // Line from center to start of arc
            pathFigure.Segments.Add(new LineSegment(new Point(startX, startY), true));

            // Arc segment
            pathFigure.Segments.Add(new ArcSegment
            {
                Point = new Point(endX, endY),
                Size = new Size(radius, radius),
                IsLargeArc = isLargeArc,
                SweepDirection = SweepDirection.Clockwise
            });

            var pathGeometry = new PathGeometry();
            pathGeometry.Figures.Add(pathFigure);

            return new Path
            {
                Data = pathGeometry,
                Fill = new SolidColorBrush(fillColor),
                Stroke = new SolidColorBrush(Colors.White),
                StrokeThickness = 1,
                Cursor = Cursors.Hand
            };
        }
    }
}