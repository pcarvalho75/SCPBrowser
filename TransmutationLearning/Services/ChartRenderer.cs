using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using SCPBrowser.Controls;

namespace TransmutationLearning.Services
{
    /// <summary>
    /// Renders all charts (histograms, pie charts, dot plots, bar charts)
    /// </summary>
    public class ChartRenderer
    {
        private readonly ColorService _colorService;

        public ChartRenderer(ColorService colorService)
        {
            _colorService = colorService;
        }

        #region Histogram

        public void DrawHistogram(Canvas canvas, List<double> deltaValues, double threshold, HashSet<string> validCellTypes)
        {
            canvas.Children.Clear();

            if (deltaValues == null || deltaValues.Count == 0 || canvas.ActualWidth <= 0 || canvas.ActualHeight <= 0)
                return;

            var (binEdges, counts) = StatisticsHelper.ComputeHistogram(deltaValues, 40);
            if (counts.Length == 0) return;

            double width = canvas.ActualWidth;
            double height = canvas.ActualHeight;
            double barWidth = width / counts.Length;
            int maxCount = counts.Max();

            double minDelta = binEdges[0];
            double maxDelta = binEdges[binEdges.Length - 1];

            // Draw bars
            for (int i = 0; i < counts.Length; i++)
            {
                double barHeight = maxCount > 0 ? (counts[i] * Math.Max(0, height - 20) / maxCount) : 0;
                double binCenter = (binEdges[i] + binEdges[i + 1]) / 2;

                // Color based on threshold
                bool aboveThreshold = binCenter >= threshold;
                var brush = aboveThreshold
                    ? new SolidColorBrush(Color.FromRgb(74, 144, 226))
                    : new SolidColorBrush(Color.FromRgb(200, 200, 200));

                var rect = new Rectangle
                {
                    Width = Math.Max(barWidth - 1, 1),
                    Height = barHeight,
                    Fill = brush
                };

                Canvas.SetLeft(rect, i * barWidth);
                Canvas.SetBottom(rect, 20);
                canvas.Children.Add(rect);
            }

            // Draw threshold line
            if (threshold >= minDelta && threshold <= maxDelta)
            {
                double thresholdX = ((threshold - minDelta) / (maxDelta - minDelta)) * width;

                var line = new Line
                {
                    X1 = thresholdX,
                    Y1 = 0,
                    X2 = thresholdX,
                    Y2 = height - 20,
                    Stroke = new SolidColorBrush(Color.FromRgb(220, 38, 38)),
                    StrokeThickness = 2,
                    StrokeDashArray = new DoubleCollection { 4, 2 }
                };
                canvas.Children.Add(line);

                // Threshold label
                var label = new TextBlock
                {
                    Text = $"τ={threshold:F3}",
                    FontSize = 9,
                    Foreground = new SolidColorBrush(Color.FromRgb(220, 38, 38))
                };
                Canvas.SetLeft(label, thresholdX + 3);
                Canvas.SetTop(label, 2);
                canvas.Children.Add(label);
            }

            // Draw x-axis labels
            DrawAxisLabel(canvas, minDelta.ToString("F2"), 0, height - 15);
            DrawAxisLabel(canvas, maxDelta.ToString("F2"), width - 30, height - 15);
        }

        private void DrawAxisLabel(Canvas canvas, string text, double x, double y)
        {
            var label = new TextBlock
            {
                Text = text,
                FontSize = 9,
                Foreground = new SolidColorBrush(Color.FromRgb(100, 100, 100))
            };
            Canvas.SetLeft(label, x);
            Canvas.SetTop(label, y);
            canvas.Children.Add(label);
        }

        #endregion

        #region Pie Charts

        public void DrawPieChart(Canvas canvas, List<CellTypeStatistics> stats) =>
            DrawPie(canvas, stats?.Select(s => (s.CellType, s.RetainedCount)), pieCentre: 0.35, box: 10, fontSize: 9, longest: 12);

        public void DrawDistributionPieChart(Canvas canvas, Dictionary<string, int> distribution) =>
            DrawPie(canvas, distribution?.OrderByDescending(x => x.Value).Select(x => (x.Key, x.Value)), pieCentre: 0.4, box: 8, fontSize: 8, longest: 10);

        /// <summary>
        /// A pie with its legend to the right. Every type with a cell has a slice; one too small to be seen is drawn as wide as
        /// SCPBrowser draws it, so the slices always close the circle.
        /// </summary>
        private void DrawPie(Canvas canvas, IEnumerable<(string Type, int Cells)> counts, double pieCentre, double box, double fontSize, int longest)
        {
            canvas.Children.Clear();

            double width = canvas.ActualWidth;
            double height = canvas.ActualHeight;
            var types = counts?.Where(c => c.Cells > 0).ToList();
            if (types == null || types.Count == 0 || width <= 0 || height <= 0)
                return;

            double centerX = width * pieCentre;
            double centerY = height / 2;
            double radius = Math.Min(centerX, centerY) - 10;
            if (radius > 0)
            {
                const double smallestRimWidth = 2.5;
                var sweeps = PieChartControl.SweepAngles(types.Select(t => t.Cells).ToList(), smallestRimWidth / radius * 180 / Math.PI, out var widened);
                double startAngle = -90; // Start from top
                for (int i = 0; i < types.Count; i++)
                {
                    DrawPieSlice(canvas, centerX, centerY, radius, startAngle, sweeps[i], _colorService.GetColor(types[i].Type), outline: !widened[i]);
                    startAngle += sweeps[i];
                }
            }

            // Draw legend
            double legendX = width * 0.55;
            double legendY = 5;
            double legendItemHeight = Math.Clamp((height - 10) / types.Count, 0, box + 4);
            for (int i = 0; i < types.Count && legendY < height - 10; i++)
            {
                var (type, cells) = types[i];
                var rect = new Rectangle { Width = box, Height = box, Fill = new SolidColorBrush(_colorService.GetColor(type)) };
                Canvas.SetLeft(rect, legendX);
                Canvas.SetTop(rect, legendY);
                canvas.Children.Add(rect);

                var text = new TextBlock
                {
                    Text = $"{Shortened(type, longest)} ({cells})",
                    FontSize = fontSize,
                    Foreground = Brushes.Black
                };
                Canvas.SetLeft(text, legendX + box + 4);
                Canvas.SetTop(text, legendY - 1);
                canvas.Children.Add(text);

                legendY += legendItemHeight;
            }
        }

        private static string Shortened(string name, int longest) =>
            name.Length > longest ? name.Substring(0, longest - 2) + ".." : name;

        private void DrawPieSlice(Canvas canvas, double cx, double cy, double r, double startAngle, double sweepAngle, Color color, bool outline)
        {
            if (sweepAngle >= 359.999)
            {
                // Full circle
                var ellipse = new Ellipse
                {
                    Width = r * 2,
                    Height = r * 2,
                    Fill = new SolidColorBrush(color)
                };
                Canvas.SetLeft(ellipse, cx - r);
                Canvas.SetTop(ellipse, cy - r);
                canvas.Children.Add(ellipse);
                return;
            }

            double startRad = startAngle * Math.PI / 180;
            double endRad = (startAngle + sweepAngle) * Math.PI / 180;

            double x1 = cx + r * Math.Cos(startRad);
            double y1 = cy + r * Math.Sin(startRad);
            double x2 = cx + r * Math.Cos(endRad);
            double y2 = cy + r * Math.Sin(endRad);

            bool largeArc = sweepAngle > 180;

            var path = new System.Windows.Shapes.Path
            {
                Fill = new SolidColorBrush(color),
                Stroke = outline ? Brushes.White : null, // it would cover most of a very narrow slice
                StrokeThickness = 1
            };

            var figure = new PathFigure { StartPoint = new Point(cx, cy) };
            figure.Segments.Add(new LineSegment(new Point(x1, y1), false));
            figure.Segments.Add(new ArcSegment(
                new Point(x2, y2),
                new Size(r, r),
                0,
                largeArc,
                SweepDirection.Clockwise,
                false));
            figure.Segments.Add(new LineSegment(new Point(cx, cy), false));

            var geometry = new PathGeometry();
            geometry.Figures.Add(figure);
            path.Data = geometry;

            canvas.Children.Add(path);
        }

        #endregion

        #region Dot Plot

        public void DrawDotPlot(Canvas canvas, List<ProteinStatistics> markers, List<string> cellTypes)
        {
            canvas.Children.Clear();

            if (markers == null || markers.Count == 0 || cellTypes == null || cellTypes.Count == 0)
                return;

            if (canvas.ActualWidth <= 0 || canvas.ActualHeight <= 0)
                return;

            double width = canvas.ActualWidth;
            double height = canvas.ActualHeight;

            // Layout parameters
            double labelWidth = 80;  // Space for protein names on left
            double labelHeight = 60; // Space for cell type labels on bottom
            double plotWidth = Math.Max(0, width - labelWidth - 10);
            double plotHeight = Math.Max(0, height - labelHeight - 10);

            // Limit to top 30 markers for readability
            var displayMarkers = markers.Take(30).ToList();

            double cellWidth = plotWidth / cellTypes.Count;
            double rowHeight = Math.Min(plotHeight / displayMarkers.Count, 18);
            double maxRadius = Math.Max(0, Math.Min(cellWidth, rowHeight) / 2 - 2);

            // Find expression range for color scaling
            double minExpr = double.MaxValue;
            double maxExpr = double.MinValue;
            foreach (var marker in displayMarkers)
            {
                foreach (var ct in cellTypes)
                {
                    if (marker.CellTypeMetrics.TryGetValue(ct, out var m) && m.MedianExpression > 0)
                    {
                        minExpr = Math.Min(minExpr, m.MedianExpression);
                        maxExpr = Math.Max(maxExpr, m.MedianExpression);
                    }
                }
            }
            if (minExpr == double.MaxValue) minExpr = 0;
            if (maxExpr == double.MinValue) maxExpr = 1;
            double exprRange = maxExpr - minExpr;
            if (exprRange < 0.1) exprRange = 1;

            // Draw dots
            for (int row = 0; row < displayMarkers.Count; row++)
            {
                var marker = displayMarkers[row];
                double y = 5 + row * rowHeight + rowHeight / 2;

                // Protein label
                var proteinLabel = new TextBlock
                {
                    Text = Shortened(marker.ProteinName, 10),
                    FontSize = 9,
                    Foreground = Brushes.Black,
                    TextAlignment = TextAlignment.Right,
                    Width = labelWidth - 5
                };
                Canvas.SetLeft(proteinLabel, 0);
                Canvas.SetTop(proteinLabel, y - 6);
                canvas.Children.Add(proteinLabel);

                // Dots for each cell type
                for (int col = 0; col < cellTypes.Count; col++)
                {
                    var cellType = cellTypes[col];
                    double x = labelWidth + col * cellWidth + cellWidth / 2;

                    // A type that never detects the protein gets no dot.
                    if (marker.CellTypeMetrics.TryGetValue(cellType, out var metrics) && metrics.DetectionRate > 0)
                    {
                        // Size based on detection rate (0-1)
                        double radius = Math.Max(1, metrics.DetectionRate * maxRadius);

                        // Color based on expression (blue gradient)
                        double normExpr = exprRange > 0
                            ? (metrics.MedianExpression - minExpr) / exprRange
                            : 0.5;
                        normExpr = Math.Max(0, Math.Min(1, normExpr));

                        byte r = (byte)(220 - normExpr * 170);  // 220 -> 50
                        byte g = (byte)(230 - normExpr * 150);  // 230 -> 80
                        byte b = (byte)(240 - normExpr * 40);   // 240 -> 200

                        var dot = new Ellipse
                        {
                            Width = radius * 2,
                            Height = radius * 2,
                            Fill = new SolidColorBrush(Color.FromRgb(r, g, b)),
                            Stroke = new SolidColorBrush(Color.FromRgb(100, 100, 100)),
                            StrokeThickness = 0.5,
                            ToolTip = $"{marker.ProteinName}\n{cellType}\nDetect: {metrics.DetectionRate:P0}\nExpr: {metrics.MedianExpression:F2}"
                        };
                        Canvas.SetLeft(dot, x - radius);
                        Canvas.SetTop(dot, y - radius);
                        canvas.Children.Add(dot);
                    }
                }
            }

            // Draw cell type labels at bottom
            for (int col = 0; col < cellTypes.Count; col++)
            {
                var cellType = cellTypes[col];
                double x = labelWidth + col * cellWidth + cellWidth / 2;

                var label = new TextBlock
                {
                    Text = Shortened(cellType, 12),
                    FontSize = 9,
                    Foreground = Brushes.Black,
                    RenderTransform = new RotateTransform(45)
                };
                Canvas.SetLeft(label, x - 5);
                Canvas.SetTop(label, plotHeight + 10);
                canvas.Children.Add(label);
            }

            // Draw legend if space permits
            if (width > 400)
            {
                DrawDotPlotLegend(canvas, width - 80, 5, maxRadius);
            }
        }

        private void DrawDotPlotLegend(Canvas canvas, double x, double y, double maxRadius)
        {
            // Size legend
            var sizeLabel = new TextBlock
            {
                Text = "Size: Detection",
                FontSize = 8,
                Foreground = Brushes.Gray
            };
            Canvas.SetLeft(sizeLabel, x);
            Canvas.SetTop(sizeLabel, y);
            canvas.Children.Add(sizeLabel);

            // Small dot (25%)
            var smallDot = new Ellipse
            {
                Width = maxRadius * 0.5,
                Height = maxRadius * 0.5,
                Fill = Brushes.LightGray,
                Stroke = Brushes.Gray,
                StrokeThickness = 0.5
            };
            Canvas.SetLeft(smallDot, x);
            Canvas.SetTop(smallDot, y + 15);
            canvas.Children.Add(smallDot);

            var smallLabel = new TextBlock { Text = "25%", FontSize = 7, Foreground = Brushes.Gray };
            Canvas.SetLeft(smallLabel, x + maxRadius * 0.5 + 3);
            Canvas.SetTop(smallLabel, y + 15);
            canvas.Children.Add(smallLabel);

            // Large dot (100%)
            var largeDot = new Ellipse
            {
                Width = maxRadius * 2,
                Height = maxRadius * 2,
                Fill = Brushes.LightGray,
                Stroke = Brushes.Gray,
                StrokeThickness = 0.5
            };
            Canvas.SetLeft(largeDot, x);
            Canvas.SetTop(largeDot, y + 30);
            canvas.Children.Add(largeDot);

            var largeLabel = new TextBlock { Text = "100%", FontSize = 7, Foreground = Brushes.Gray };
            Canvas.SetLeft(largeLabel, x + maxRadius * 2 + 3);
            Canvas.SetTop(largeLabel, y + 35);
            canvas.Children.Add(largeLabel);
        }

        #endregion

        #region Bar Charts

        public void DrawMarkersPerTypeChart(Canvas canvas, Dictionary<string, List<ProteinStatistics>> markersByCellType)
        {
            canvas.Children.Clear();

            if (markersByCellType == null || markersByCellType.Count == 0)
                return;

            if (canvas.ActualWidth <= 0 || canvas.ActualHeight <= 0)
                return;

            var markerCounts = markersByCellType
                .Select(kvp => new { CellType = kvp.Key, Count = kvp.Value.Count })
                .OrderByDescending(x => x.Count)
                .ToList();

            if (markerCounts.Count == 0) return;

            double width = canvas.ActualWidth;
            double height = canvas.ActualHeight;

            int maxCount = markerCounts.Max(x => x.Count);
            double barHeight = Math.Clamp((height - 10) / markerCounts.Count, 0, 20);
            double labelWidth = 100;
            double barAreaWidth = Math.Max(0, width - labelWidth - 40);

            for (int i = 0; i < markerCounts.Count; i++)
            {
                var item = markerCounts[i];
                double y = 5 + i * barHeight;

                // Cell type label
                var label = new TextBlock
                {
                    Text = Shortened(item.CellType, 15),
                    FontSize = 9,
                    Foreground = Brushes.Black,
                    TextAlignment = TextAlignment.Right,
                    Width = labelWidth - 5
                };
                Canvas.SetLeft(label, 0);
                Canvas.SetTop(label, y + 2);
                canvas.Children.Add(label);

                // Bar
                double barWidth = maxCount > 0 ? (item.Count * barAreaWidth / maxCount) : 0;
                var color = _colorService.GetColor(item.CellType);

                var bar = new Rectangle
                {
                    Width = Math.Max(barWidth, 2),
                    Height = Math.Max(1, barHeight - 4),
                    Fill = new SolidColorBrush(color),
                    RadiusX = 2,
                    RadiusY = 2
                };
                Canvas.SetLeft(bar, labelWidth);
                Canvas.SetTop(bar, y + 2);
                canvas.Children.Add(bar);

                // Count label
                var countLabel = new TextBlock
                {
                    Text = item.Count.ToString(),
                    FontSize = 9,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = Brushes.Black
                };
                Canvas.SetLeft(countLabel, labelWidth + barWidth + 5);
                Canvas.SetTop(countLabel, y + 2);
                canvas.Children.Add(countLabel);
            }
        }

        #endregion
    }
}
