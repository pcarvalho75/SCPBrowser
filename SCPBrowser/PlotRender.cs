using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace SCPBrowser
{
    /// <summary>
    /// Handles rendering of scatter plot including axes, grid, data points, and color legend
    /// </summary>
    public class PlotRenderer
    {
        private const double PlotMarginLeft = 80;
        private const double PlotMarginRight = 20;
        private const double PlotMarginTop = 20;
        private const double PlotMarginBottom = 60;

        private const double MarkerSize = 10;
        private const int NumTicksX = 5;
        private const int NumTicksY = 5;

        // Selection styling constants
        private static readonly Color UnselectedGray = Color.FromRgb(210, 210, 210);
        private const double UnselectedOpacity = 0.5;

        private double _minX, _maxX, _minY, _maxY;
        private bool _useLogLog;

        /// <summary>
        /// When true the underlying data is a gene × sample matrix (no peptide/precursor dimension), so the axis
        /// titles read "Proteins" / "Total Intensity" instead of "Peptides" / "Summed Precursor Quantity".
        /// </summary>
        public bool IsGeneMatrix { get; set; }

        public double MinX => _minX;
        public double MaxX => _maxX;
        public double MinY => _minY;
        public double MaxY => _maxY;

        public void CalculateAxisRanges(List<int> peptideCounts, List<double> ticValues, bool useLogLog)
        {
            _useLogLog = useLogLog;

            double minX = peptideCounts.Min();
            double maxX = peptideCounts.Max();
            double minY = ticValues.Where(v => v > 0).Min();
            double maxY = ticValues.Max();

            if (useLogLog)
            {
                minX = Math.Log10(Math.Max(minX, 1));
                maxX = Math.Log10(maxX);
                minY = Math.Log10(Math.Max(minY, 1));
                maxY = Math.Log10(maxY);
            }

            _minX = minX;
            _maxX = maxX;
            _minY = minY;
            _maxY = maxY;
        }




        /// <summary>
        /// The value an axis of the QC view shows for a raw peptide count or TIC: log10 in log-log mode, where values
        /// below 1 sit at 1 (0 on the axis); the value itself otherwise.
        /// </summary>
        public static double ToAxisValue(double value, bool useLogLog) =>
            useLogLog ? Math.Log10(Math.Max(value, 1)) : value;

        /// <summary>The transform of the Peptide/TIC view at this canvas size, from the ranges of the last draw.</summary>
        public PlotTransform CreateTransform(double canvasWidth, double canvasHeight) => new PlotTransform(
            _minX, _maxX, _minY, _maxY, _useLogLog,
            PlotMarginLeft, PlotMarginRight, PlotMarginTop, PlotMarginBottom, inset: 0,
            canvasWidth, canvasHeight);

        public Point DataToScreen(double dataX, double dataY, double canvasWidth, double canvasHeight) =>
            CreateTransform(canvasWidth, canvasHeight).DataToScreen(dataX, dataY);

        /// <summary>The exact inverse of <see cref="DataToScreen"/>: peptide count and TIC, not their log10.</summary>
        public Point ScreenToData(Point screenPoint, double canvasWidth, double canvasHeight) =>
            CreateTransform(canvasWidth, canvasHeight).ScreenToData(screenPoint);

        public bool IsPointInPlotArea(Point screenPoint, double canvasWidth, double canvasHeight) =>
            CreateTransform(canvasWidth, canvasHeight).IsInPlotArea(screenPoint);

        /// <summary>Draws the empty plot frame with a message in its middle, for a view that has nothing to plot.</summary>
        public void DrawMessageFrame(Canvas canvas, double canvasWidth, double canvasHeight, string message)
        {
            double plotWidth = canvasWidth - PlotMarginLeft - PlotMarginRight;
            double plotHeight = canvasHeight - PlotMarginTop - PlotMarginBottom;
            if (plotWidth <= 0 || plotHeight <= 0)
                return;

            var frame = new Rectangle
            {
                Width = plotWidth,
                Height = plotHeight,
                Stroke = new SolidColorBrush(Color.FromRgb(170, 170, 170)),
                StrokeThickness = 1
            };
            Canvas.SetLeft(frame, PlotMarginLeft);
            Canvas.SetTop(frame, PlotMarginTop);
            canvas.Children.Add(frame);

            var text = new TextBlock
            {
                Text = message,
                FontSize = 14,
                Foreground = new SolidColorBrush(Color.FromRgb(70, 70, 70)),
                TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = Math.Max(60, plotWidth - 40)
            };
            text.Measure(new Size(text.MaxWidth, double.PositiveInfinity));
            Canvas.SetLeft(text, PlotMarginLeft + (plotWidth - text.DesiredSize.Width) / 2);
            Canvas.SetTop(text, PlotMarginTop + (plotHeight - text.DesiredSize.Height) / 2);
            canvas.Children.Add(text);
        }

        public void DrawAxesAndGrid(Canvas canvas, double canvasWidth, double canvasHeight)
        {
            double plotWidth = canvasWidth - PlotMarginLeft - PlotMarginRight;
            double plotHeight = canvasHeight - PlotMarginTop - PlotMarginBottom;

            if (plotWidth <= 0 || plotHeight <= 0)
                return;

            var axisBrush = new SolidColorBrush(Colors.Black);
            var gridBrush = new SolidColorBrush(Color.FromArgb(40, 0, 0, 0));

            // Draw axes
            var leftAxis = new Line
            {
                X1 = PlotMarginLeft,
                Y1 = PlotMarginTop,
                X2 = PlotMarginLeft,
                Y2 = canvasHeight - PlotMarginBottom,
                Stroke = axisBrush,
                StrokeThickness = 2
            };
            canvas.Children.Add(leftAxis);

            var bottomAxis = new Line
            {
                X1 = PlotMarginLeft,
                Y1 = canvasHeight - PlotMarginBottom,
                X2 = canvasWidth - PlotMarginRight,
                Y2 = canvasHeight - PlotMarginBottom,
                Stroke = axisBrush,
                StrokeThickness = 2
            };
            canvas.Children.Add(bottomAxis);

            // Draw X-axis ticks and labels
            for (int i = 0; i <= NumTicksX; i++)
            {
                double fraction = (double)i / NumTicksX;
                double x = PlotMarginLeft + fraction * plotWidth;
                double value = _minX + fraction * (_maxX - _minX);

                var gridLine = new Line
                {
                    X1 = x,
                    Y1 = PlotMarginTop,
                    X2 = x,
                    Y2 = canvasHeight - PlotMarginBottom,
                    Stroke = gridBrush,
                    StrokeThickness = 1,
                    StrokeDashArray = new DoubleCollection { 4, 4 }
                };
                canvas.Children.Add(gridLine);

                var tick = new Line
                {
                    X1 = x,
                    Y1 = canvasHeight - PlotMarginBottom,
                    X2 = x,
                    Y2 = canvasHeight - PlotMarginBottom + 5,
                    Stroke = axisBrush,
                    StrokeThickness = 2
                };
                canvas.Children.Add(tick);

                double tickValue = _useLogLog ? Math.Pow(10, value) : value;
                var label = new TextBlock
                {
                    Text = tickValue.ToString("N0"),
                    FontSize = 10,
                    Foreground = axisBrush
                };
                ExportLabel.Set(label, tickValue.ToString("N0", CultureInfo.InvariantCulture), ExportLabel.Centred);
                label.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                Canvas.SetLeft(label, x - label.DesiredSize.Width / 2);
                Canvas.SetTop(label, canvasHeight - PlotMarginBottom + 8);
                canvas.Children.Add(label);
            }

            // Draw Y-axis ticks and labels
            for (int i = 0; i <= NumTicksY; i++)
            {
                double fraction = (double)i / NumTicksY;
                double y = canvasHeight - PlotMarginBottom - fraction * plotHeight;
                double value = _minY + fraction * (_maxY - _minY);

                var gridLine = new Line
                {
                    X1 = PlotMarginLeft,
                    Y1 = y,
                    X2 = canvasWidth - PlotMarginRight,
                    Y2 = y,
                    Stroke = gridBrush,
                    StrokeThickness = 1,
                    StrokeDashArray = new DoubleCollection { 4, 4 }
                };
                canvas.Children.Add(gridLine);

                var tick = new Line
                {
                    X1 = PlotMarginLeft - 5,
                    Y1 = y,
                    X2 = PlotMarginLeft,
                    Y2 = y,
                    Stroke = axisBrush,
                    StrokeThickness = 2
                };
                canvas.Children.Add(tick);

                double tickValue = _useLogLog ? Math.Pow(10, value) : value;
                var label = new TextBlock
                {
                    Text = tickValue.ToString("E1"),
                    FontSize = 10,
                    Foreground = axisBrush
                };
                ExportLabel.Set(label, tickValue.ToString("E1", CultureInfo.InvariantCulture), ExportLabel.RightAligned);
                label.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                Canvas.SetLeft(label, PlotMarginLeft - label.DesiredSize.Width - 8);
                Canvas.SetTop(label, y - label.DesiredSize.Height / 2);
                canvas.Children.Add(label);
            }

            // Draw axis labels
            string xBase = IsGeneMatrix ? "Number of Proteins" : "Number of Peptides";
            var xLabel = new TextBlock
            {
                Text = _useLogLog ? $"{xBase} [Log Scale]" : xBase,
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = axisBrush
            };
            xLabel.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            Canvas.SetLeft(xLabel, PlotMarginLeft + plotWidth / 2 - xLabel.DesiredSize.Width / 2);
            Canvas.SetTop(xLabel, canvasHeight - 20);
            canvas.Children.Add(xLabel);

            // The Y value of a run is the sum of DIA-NN's Precursor.Quantity over its passing precursors
            // (ParquetDataService, ColumnMapping.DefaultQuantityColumn): neither a total ion current nor an MS1 area.
            string yBase = IsGeneMatrix ? "Total Intensity" : "Summed Precursor Quantity";
            var yLabel = new TextBlock
            {
                Text = _useLogLog ? $"{yBase} [Log Scale]" : yBase,
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = axisBrush,
                RenderTransform = new RotateTransform(-90)
            };
            yLabel.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            Canvas.SetLeft(yLabel, 15);
            Canvas.SetTop(yLabel, PlotMarginTop + plotHeight / 2 + yLabel.DesiredSize.Width / 2);
            canvas.Children.Add(yLabel);
        }

        /// <summary>The Peptide/TIC points coloured by contaminant ratio, placed through the view's transform.</summary>
        public List<DataPoint> BuildDataPoints(PlotTransform transform, List<string> rawFiles, List<int> peptideCounts,
            List<double> ticValues, List<int> proteinCounts, List<double> contaminantRatios)
        {
            var dataPoints = new List<DataPoint>();
            double maxRatio = contaminantRatios.Max();
            if (maxRatio < 0.01) maxRatio = 0.05;

            for (int i = 0; i < rawFiles.Count; i++)
            {
                if (ticValues[i] <= 0)
                    continue;

                Point screenPos = transform.DataToScreen(peptideCounts[i], ticValues[i]);

                double normalizedRatio = contaminantRatios[i] / maxRatio;
                Color markerColor = ColorMapper.GetViridisColor(normalizedRatio);

                dataPoints.Add(new DataPoint
                {
                    RunName = rawFiles[i],
                    PeptideCount = peptideCounts[i],
                    TicValue = ticValues[i],
                    ProteinCount = proteinCounts[i],
                    ContaminantRatio = contaminantRatios[i],
                    XScreen = screenPos.X,
                    YScreen = screenPos.Y,
                    FillColor = markerColor,
                    StrokeColor = PointLayer.Outline,
                    Diameter = MarkerSize,
                    BaseColor = markerColor,
                    IsSelected = true
                });
            }

            return dataPoints;
        }
    }

    /// <summary>
    /// The text a label of the plot shows in a saved or copied image when it differs from the screen. Numbers in an
    /// exported figure are written with the invariant culture (ten thousand reads 10,000 on every machine), while the
    /// screen keeps the user's own number format. Each label also says how it is anchored, so that a text of another
    /// width stays centred under its tick or aligned against its axis.
    /// </summary>
    public static class ExportLabel
    {
        public const double LeftAligned = 0;
        public const double Centred = 0.5;
        public const double RightAligned = 1;

        public static readonly DependencyProperty TextProperty = DependencyProperty.RegisterAttached(
            "Text", typeof(string), typeof(ExportLabel), new PropertyMetadata(null));

        public static readonly DependencyProperty AnchorProperty = DependencyProperty.RegisterAttached(
            "Anchor", typeof(double), typeof(ExportLabel), new PropertyMetadata(LeftAligned));

        /// <summary>Gives <paramref name="label"/> its exported text and how it is anchored (0 left, 0.5 centre, 1 right).</summary>
        public static void Set(TextBlock label, string text, double anchor)
        {
            label.SetValue(TextProperty, text);
            label.SetValue(AnchorProperty, anchor);
        }

        public static string GetText(TextBlock label) => (string)label.GetValue(TextProperty);

        /// <summary>
        /// Puts the exported text into every label of <paramref name="canvas"/> that has one, keeping it anchored, and
        /// returns what puts the screen text and position back. The texts used are added to <paramref name="used"/>.
        /// </summary>
        public static Action Apply(Canvas canvas, List<string> used)
        {
            var restore = new List<Action>();
            var unbounded = new Size(double.PositiveInfinity, double.PositiveInfinity);
            foreach (var label in canvas.Children.OfType<TextBlock>())
            {
                string text = GetText(label);
                if (text == null)
                    continue;
                used.Add(text);
                if (text == label.Text)
                    continue;
                string screenText = label.Text;
                double left = Canvas.GetLeft(label);
                label.Measure(unbounded);
                double screenWidth = label.DesiredSize.Width;
                label.Text = text;
                label.Measure(unbounded);
                if (!double.IsNaN(left))
                    Canvas.SetLeft(label, left + (screenWidth - label.DesiredSize.Width) * (double)label.GetValue(AnchorProperty));
                restore.Add(() =>
                {
                    label.Text = screenText;
                    Canvas.SetLeft(label, left);
                });
            }
            canvas.UpdateLayout();
            return () =>
            {
                foreach (var undo in restore)
                    undo();
                canvas.UpdateLayout();
            };
        }
    }

    /// <summary>
    /// The points of one draw bucketed by screen position, so that the point under the mouse is looked for among the
    /// few nearby instead of all of them. It answers as a scan of every point in drawing order would: the nearest point
    /// within the tolerance (inclusive), the earlier one on a tie. A hidden point is never the answer.
    /// </summary>
    public sealed class PointGrid
    {
        private readonly IReadOnlyList<DataPoint> _points;
        private readonly double _cellSize;
        private readonly Dictionary<(int X, int Y), List<int>> _cells = new();

        public PointGrid(IReadOnlyList<DataPoint> points, double cellSize)
        {
            _points = points ?? (IReadOnlyList<DataPoint>)Array.Empty<DataPoint>();
            _cellSize = cellSize;
            for (int i = 0; i < _points.Count; i++)
            {
                var point = _points[i];
                if (point == null || !double.IsFinite(point.XScreen) || !double.IsFinite(point.YScreen))
                    continue;
                var key = CellOf(point.XScreen, point.YScreen);
                if (!_cells.TryGetValue(key, out var members))
                    _cells[key] = members = new List<int>();
                members.Add(i);
            }
        }

        private (int X, int Y) CellOf(double x, double y)
        {
            static int Index(double v) => (int)Math.Clamp(Math.Floor(v), int.MinValue / 2, int.MaxValue / 2);
            return (Index(x / _cellSize), Index(y / _cellSize));
        }

        /// <summary>The nearest point that is not hidden within <paramref name="tolerance"/> of <paramref name="position"/>, or null.</summary>
        public DataPoint Nearest(Point position, double tolerance)
        {
            if (!double.IsFinite(position.X) || !double.IsFinite(position.Y))
                return null;
            int reach = (int)Math.Ceiling(tolerance / _cellSize);
            var (cx, cy) = CellOf(position.X, position.Y);
            int best = -1;
            double bestDistanceSquared = tolerance * tolerance;
            for (int gx = cx - reach; gx <= cx + reach; gx++)
            {
                for (int gy = cy - reach; gy <= cy + reach; gy++)
                {
                    if (!_cells.TryGetValue((gx, gy), out var members))
                        continue;
                    foreach (int i in members)
                    {
                        var point = _points[i];
                        if (point.IsHidden)
                            continue;
                        double dx = point.XScreen - position.X, dy = point.YScreen - position.Y;
                        double distanceSquared = dx * dx + dy * dy;
                        if (distanceSquared < bestDistanceSquared || (distanceSquared == bestDistanceSquared && (best < 0 || i < best)))
                        {
                            bestDistanceSquared = distanceSquared;
                            best = i;
                        }
                    }
                }
            }
            return best < 0 ? null : _points[best];
        }
    }

    /// <summary>
    /// The points of a scatter plot drawn as one visual: each point a disc with a one-pixel outline, at its opacity
    /// and diameter, in list order, hidden points left out. A point is drawn as an outlined Ellipse shape of that
    /// diameter drew it (the outline centred half a pixel inside the edge); a faded point of one colour gets its
    /// opacity in its colour rather than in a layer of its own. Brushes and pens are frozen and made once per colour. The layer takes
    /// no mouse input: the plot finds points by their position.
    /// </summary>
    public sealed class PointLayer : FrameworkElement
    {
        /// <summary>The outline of a point drawn in its own colour.</summary>
        public static readonly Color Outline = Color.FromRgb(50, 50, 50);

        // Enough for every colour of a large contaminant gradient; past it the cache starts again at the next draw.
        private const int MaxCachedColours = 4096;
        private readonly Dictionary<Color, SolidColorBrush> _brushes = new();
        private readonly Dictionary<Color, Pen> _pens = new();
        private IReadOnlyList<DataPoint> _points = Array.Empty<DataPoint>();

        public PointLayer()
        {
            IsHitTestVisible = false;
        }

        /// <summary>The points this layer draws: those it was given that are not hidden, in drawing order.</summary>
        public IReadOnlyList<DataPoint> DrawnPoints => _points.Where(p => p != null && !p.IsHidden).ToList();

        /// <summary>Draws these points from now on; their drawing state is read at each render.</summary>
        public void Show(IReadOnlyList<DataPoint> points)
        {
            _points = points ?? (IReadOnlyList<DataPoint>)Array.Empty<DataPoint>();
            if (_brushes.Count > MaxCachedColours || _pens.Count > MaxCachedColours)
            {
                _brushes.Clear();
                _pens.Clear();
            }
            InvalidateVisual();
        }

        protected override void OnRender(DrawingContext dc)
        {
            foreach (var point in _points)
            {
                if (point == null || point.IsHidden)
                    continue;
                var centre = new Point(point.XScreen, point.YScreen);
                double outer = point.Diameter / 2;
                double radius = outer - 0.5; // the outline's centre line
                if (point.Opacity >= 1)
                {
                    dc.DrawEllipse(BrushOf(point.FillColor), PenOf(point.StrokeColor), centre, radius, radius);
                }
                else if (point.FillColor == point.StrokeColor)
                {
                    // Inside and outline of one colour (a grey dot) make one disc, and its opacity goes into the
                    // colour: what the faded shape drew, without a layer per point.
                    dc.DrawEllipse(BrushOf(Faded(point.FillColor, point.Opacity)), null, centre, outer, outer);
                }
                else
                {
                    // Another colour inside (a grey dot showing a module score): faded as one, in a layer clipped to
                    // the point, as the shape was.
                    dc.PushClip(new RectangleGeometry(new Rect(centre.X - outer - 1, centre.Y - outer - 1, 2 * outer + 2, 2 * outer + 2)));
                    dc.PushOpacity(point.Opacity);
                    dc.DrawEllipse(BrushOf(point.FillColor), PenOf(point.StrokeColor), centre, radius, radius);
                    dc.Pop();
                    dc.Pop();
                }
            }
        }

        private static Color Faded(Color colour, double opacity) =>
            Color.FromArgb((byte)Math.Round(colour.A * Math.Clamp(opacity, 0, 1)), colour.R, colour.G, colour.B);

        private SolidColorBrush BrushOf(Color colour)
        {
            if (!_brushes.TryGetValue(colour, out var brush))
            {
                brush = new SolidColorBrush(colour);
                brush.Freeze();
                _brushes[colour] = brush;
            }
            return brush;
        }

        private Pen PenOf(Color colour)
        {
            if (!_pens.TryGetValue(colour, out var pen))
            {
                pen = new Pen(BrushOf(colour), 1);
                pen.Freeze();
                _pens[colour] = pen;
            }
            return pen;
        }
    }

    /// <summary>
    /// Maps one view's data coordinates to canvas pixels and back. Each view (Peptide/TIC, PCA, UMAP) builds one per
    /// draw from its own axis ranges, margins and marker inset, and everything that converts between the two (drawing,
    /// the lasso, hit testing) uses that one object. With a log scale the ranges are in log10 units: data pass through
    /// log10(max(v, 1)) on the way in and 10^ on the way out, so values of at least 1 round-trip exactly (smaller ones
    /// are drawn at 1 and come back as 1). Geometry drawn on the plot (a lasso) is kept in axis units instead
    /// (<see cref="ScreenToAxis"/> and <see cref="AxisToScreen"/>), a linear map that is reversible everywhere,
    /// outside the plot rectangle and below 1 included.
    /// </summary>
    public sealed class PlotTransform
    {
        private readonly double _minX, _maxX, _minY, _maxY;
        private readonly double _left, _right, _top, _bottom, _inset;
        private readonly double _canvasWidth, _canvasHeight;

        public PlotTransform(double minX, double maxX, double minY, double maxY, bool logScale,
            double marginLeft, double marginRight, double marginTop, double marginBottom, double inset,
            double canvasWidth, double canvasHeight)
        {
            _minX = minX; _maxX = maxX; _minY = minY; _maxY = maxY;
            LogScale = logScale;
            _left = marginLeft; _right = marginRight; _top = marginTop; _bottom = marginBottom;
            _inset = inset;
            _canvasWidth = canvasWidth; _canvasHeight = canvasHeight;
            _createdOnThisThread++;
        }

        [ThreadStatic] private static int _createdOnThisThread;

        /// <summary>How many transforms the current thread has built (a diagnostic: a draw should build one).</summary>
        public static int CreatedOnThisThread => _createdOnThisThread;

        /// <summary>True when both axes are log10 axes.</summary>
        public bool LogScale { get; }

        // The span markers are placed on: the plot rectangle less the inset on each side (never below one pixel).
        private double SpanX => _inset > 0 ? Math.Max(1, _canvasWidth - _left - _right - 2 * _inset) : _canvasWidth - _left - _right;
        private double SpanY => _inset > 0 ? Math.Max(1, _canvasHeight - _top - _bottom - 2 * _inset) : _canvasHeight - _top - _bottom;

        public Point DataToScreen(double dataX, double dataY) =>
            AxisToScreen(new Point(PlotRenderer.ToAxisValue(dataX, LogScale), PlotRenderer.ToAxisValue(dataY, LogScale)));

        public Point ScreenToData(Point screenPoint)
        {
            Point axis = ScreenToAxis(screenPoint);
            return LogScale ? new Point(Math.Pow(10, axis.X), Math.Pow(10, axis.Y)) : axis;
        }

        /// <summary>A position in axis units (log10 units on a log scale) to canvas pixels; no clamping.</summary>
        public Point AxisToScreen(Point axis)
        {
            double screenX = _left + _inset + (axis.X - _minX) / (_maxX - _minX) * SpanX;
            double screenY = _canvasHeight - _bottom - _inset - (axis.Y - _minY) / (_maxY - _minY) * SpanY;
            return new Point(screenX, screenY);
        }

        /// <summary>The exact inverse of <see cref="AxisToScreen"/>, for any screen point.</summary>
        public Point ScreenToAxis(Point screenPoint)
        {
            double x = (screenPoint.X - _left - _inset) / SpanX * (_maxX - _minX) + _minX;
            double y = (_canvasHeight - _bottom - _inset - screenPoint.Y) / SpanY * (_maxY - _minY) + _minY;
            return new Point(x, y);
        }

        /// <summary>True when the screen point lies inside this view's plot rectangle (its own margins).</summary>
        public bool IsInPlotArea(Point screenPoint) =>
            screenPoint.X >= _left && screenPoint.X <= _canvasWidth - _right &&
            screenPoint.Y >= _top && screenPoint.Y <= _canvasHeight - _bottom;
    }
}